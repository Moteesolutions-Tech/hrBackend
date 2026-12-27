using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Leave;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Leave schemes: the entitlement packages employees are enrolled on.
//
// Most of this file is refusals, and that is the point of a scheme. Every figure in one
// ends up on somebody's balance, so a rule that is merely absent does not fail
// visibly — it produces a plausible wrong number. A carry-over cap above the allowance
// lets somebody carry days they never had; the same leave type twice makes "how much
// annual leave" a question with two answers and no way to tell which won; a full-time
// week of zero divides by zero in every pro-rata.
//
// The enrolment half is about dates. Moving somebody between schemes mid-year is a
// fact with a date attached, and an overwrite would quietly restate what last year's
// balance was computed from.
[Collection(PostgresCollection.Name)]
public class LeaveSchemeServiceTests(PostgresFixture fixture)
{
    private static readonly DateOnly Pinned = new(2026, 9, 1);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _colleagueId;
    private Guid _annualTypeId;
    private Guid _sickTypeId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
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
            _annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual").Select(type => type.Id).FirstAsync();

            _sickTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "sick").Select(type => type.Id).FirstAsync();

            _employeeId = Guid.NewGuid();
            _colleagueId = Guid.NewGuid();

            seed.Employees.Add(new Employee
            {
                Id = _employeeId,
                TenantId = _tenantId,
                FirstName = "Ben",
                LastName = "Adeyemi",
                Email = "ben@acme.com",
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2020, 1, 1),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.Employees.Add(new Employee
            {
                Id = _colleagueId,
                TenantId = _tenantId,
                FirstName = "Chidi",
                LastName = "Nwosu",
                Email = "chidi@acme.com",
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2021, 6, 1),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private LeaveSchemeRequest Standard(
        string name = "Standard Leave Scheme",
        decimal annualDays = 25,
        decimal carryOverMax = 5,
        decimal fullTimeDaysPerWeek = 5,
        decimal fullTimeWeeklyHours = 37.5m,
        int leaveYearStartMonth = 1,
        LeaveSchemeStatus status = LeaveSchemeStatus.Active,
        IReadOnlyList<LeaveSchemeEntitlement>? entitlements = null) => new()
        {
            Name = name,
            Description = "The scheme most people are on.",
            Status = status,
            LeaveYearStartMonth = leaveYearStartMonth,
            FullTimeDaysPerWeek = fullTimeDaysPerWeek,
            FullTimeWeeklyHours = fullTimeWeeklyHours,
            MaxServiceExtraDays = 5,
            ServiceIncrements =
            [
                new LeaveServiceIncrement { AfterYears = 2, ExtraDays = 1 },
                new LeaveServiceIncrement { AfterYears = 5, ExtraDays = 5 },
            ],
            Entitlements = entitlements ??
            [
                new LeaveSchemeEntitlement
                {
                    LeaveTypeId = _annualTypeId,
                    Amount = annualDays,
                    CarryOverMax = carryOverMax,
                    CarryOverExpiryMonths = 3,
                },
            ],
        };

    // ── what a new company starts with ──────────────────────────────────────

    // Starter schemes, so the screen opens with something to read rather than empty and
    // the shape of a scheme is visible before anybody has to invent one.
    //
    // Nobody is enrolled on them, and that is the half worth pinning: an enrolment
    // changes what people are entitled to, so a figure that appeared because of a
    // seeder is a figure nobody decided. Until HR puts somebody on a scheme the leave
    // policies keep answering, which is the fallback the whole design turns on.
    [SkippableFact]
    public async Task ANewCompanyStartsWithStarterSchemesNobodyIsOn()
    {
        ServiceProvider provider = await ArrangeAsync();

        IReadOnlyList<LeaveSchemeDto> listed = await Resolve<ILeaveSchemeService>(provider)
            .ListAsync();

        Assert.NotEmpty(listed);
        Assert.All(listed, scheme => Assert.True(scheme.IsSystem));
        Assert.All(listed, scheme => Assert.Equal(0, scheme.EnrolledCount));
        Assert.All(listed, scheme => Assert.NotEmpty(scheme.Entitlements));

        // The UK starter scheme, because this tenant registered as GB. Every
        // entitlement resolves to a leave type the tenant actually has — an entitlement
        // naming nothing would be a blank row with a number beside it.
        LeaveSchemeDto standard = listed.Single(
            scheme => scheme.Name == "Standard UK Holiday Scheme");

        Assert.All(standard.Entitlements, rule => Assert.NotNull(rule.LeaveTypeName));
        Assert.Equal(
            28m, standard.Entitlements.Single(rule => rule.LeaveTypeCode == "annual").Days);

        // Sickness is deliberately not in a leave scheme: sick pay is a Sickness &
        // Absence scheme, and an allowance in both places is two answers to one
        // question.
        Assert.DoesNotContain(standard.Entitlements, rule => rule.LeaveTypeCode == "sick");
    }

    // A seeded scheme keeps its name, because an employee's contract may refer to it and
    // the seeded identity is what makes it findable after a rename spree. Its
    // entitlements are still the tenant's to change.
    [SkippableFact]
    public async Task AStarterSchemeCannotBeRenamedButCanBeRetuned()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeDto seeded = (await Resolve<ILeaveSchemeService>(provider).ListAsync())
            .First(scheme => scheme.IsSystem);

        LeaveSchemeRequest asRead = new()
        {
            Name = seeded.Name,
            Status = seeded.Status,
            LeaveYearStartMonth = seeded.LeaveYearStartMonth,
            FullTimeDaysPerWeek = seeded.FullTimeDaysPerWeek,
            FullTimeWeeklyHours = seeded.FullTimeWeeklyHours,
            PublicHolidays = seeded.PublicHolidays,
            MaxServiceExtraDays = seeded.MaxServiceExtraDays,
            ServiceIncrements = seeded.ServiceIncrements,
            Entitlements =
            [
                new LeaveSchemeEntitlement { LeaveTypeId = _annualTypeId, Amount = 31 },
            ],
        };

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        LeaveSchemeResult renamed = await schemes.UpdateAsync(
            seeded.Id, asRead with { Name = "Something Else" });

        Assert.Equal(LeaveSchemeOutcome.NotEditable, renamed.Outcome);
        Assert.Equal("name", renamed.Offending);

        LeaveSchemeResult retuned = await Resolve<ILeaveSchemeService>(provider)
            .UpdateAsync(seeded.Id, asRead);

        Assert.True(retuned.Succeeded, retuned.Outcome.ToString());
        Assert.Equal(31m, Assert.Single(retuned.Scheme!.Entitlements).Amount);
    }

    // ── creating ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ASchemeIsStoredWithItsEntitlementsAndIncrements()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard());

        Assert.True(result.Succeeded, result.Outcome.ToString());

        LeaveSchemeDto scheme = result.Scheme!;

        Assert.Equal("Standard Leave Scheme", scheme.Name);
        Assert.Equal(LeaveSchemeStatus.Active, scheme.Status);
        Assert.Equal(2, scheme.ServiceIncrements.Count);

        LeaveSchemeEntitlementDto annual = Assert.Single(scheme.Entitlements);

        Assert.Equal(_annualTypeId, annual.LeaveTypeId);
        Assert.Equal(25m, annual.Amount);

        // Resolved here rather than looked up by the client: a screen that joins the
        // type list itself is a screen that shows a bare guid while it loads.
        Assert.Equal("Annual Leave", annual.LeaveTypeName);
        Assert.Equal("annual", annual.LeaveTypeCode);
    }

    // The entitlements survive the round trip through jsonb. Worth its own test because
    // the column is serialised behind a value converter: a missing comparer would make
    // the save a no-op and the list would read back empty with no error anywhere.
    [SkippableFact]
    public async Task EntitlementsSurviveReadingTheSchemeBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Resolve<ILeaveSchemeService>(provider).CreateAsync(Standard()))
            .Scheme!.Id;

        LeaveSchemeDto? read = await Resolve<ILeaveSchemeService>(provider).GetAsync(id);

        Assert.NotNull(read);
        Assert.Single(read.Entitlements);
        Assert.Equal(25m, read.Entitlements[0].Amount);
        Assert.Equal(LeaveUnit.Days, read.Entitlements[0].Unit);
        Assert.Equal(AccrualMethod.Upfront, read.Entitlements[0].Accrual);
    }

    // A weeks allowance is converted using the scheme's own week, and the result comes
    // back alongside the raw figure. 5.6 weeks is how a UK contract is written; 28 days
    // is what a balance screen has to show, and a client repeating the conversion is a
    // client that can reach a different number.
    [SkippableFact]
    public async Task AWeeksAllowanceIsAlsoReturnedInDays()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(entitlements:
            [
                new LeaveSchemeEntitlement
                {
                    LeaveTypeId = _annualTypeId,
                    Amount = 5.6m,
                    Unit = LeaveUnit.Weeks,
                },
            ]));

        Assert.True(result.Succeeded, result.Outcome.ToString());

        LeaveSchemeEntitlementDto annual = Assert.Single(result.Scheme!.Entitlements);

        Assert.Equal(5.6m, annual.Amount);
        Assert.Equal(28m, annual.Days);
    }

    // ── refusals ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TwoSchemesCannotShareAName()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Resolve<ILeaveSchemeService>(provider).CreateAsync(Standard()))
            .Succeeded);

        LeaveSchemeResult second = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(name: "standard leave scheme"));

        Assert.Equal(LeaveSchemeOutcome.DuplicateName, second.Outcome);
    }

    // A carry-over cap above the allowance lets somebody carry days that never existed.
    // The figure still looks plausible on screen, which is why this is refused at the
    // point of writing rather than noticed later.
    [SkippableFact]
    public async Task ACarryOverCapAboveTheAllowanceIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(annualDays: 20, carryOverMax: 25));

        Assert.Equal(LeaveSchemeOutcome.InvalidAmount, result.Outcome);
    }

    // The cap is compared in the entitlement's own unit. Four weeks on a five-day week
    // is twenty days, so a cap of twenty-five is still too high — read without the
    // conversion, "25 > 4" would refuse every sensible weeks-based scheme instead.
    [SkippableFact]
    public async Task ACarryOverCapIsJudgedAgainstTheAllowanceInDays()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        LeaveSchemeResult tooHigh = await schemes.CreateAsync(Standard(entitlements:
        [
            new LeaveSchemeEntitlement
            {
                LeaveTypeId = _annualTypeId,
                Amount = 4,
                Unit = LeaveUnit.Weeks,
                CarryOverMax = 25,
            },
        ]));

        Assert.Equal(LeaveSchemeOutcome.InvalidAmount, tooHigh.Outcome);

        LeaveSchemeResult allowed = await schemes.CreateAsync(Standard(entitlements:
        [
            new LeaveSchemeEntitlement
            {
                LeaveTypeId = _annualTypeId,
                Amount = 4,
                Unit = LeaveUnit.Weeks,
                CarryOverMax = 15,
            },
        ]));

        Assert.True(allowed.Succeeded, allowed.Outcome.ToString());
    }

    [SkippableFact]
    public async Task TheSameLeaveTypeTwiceIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(entitlements:
            [
                new LeaveSchemeEntitlement { LeaveTypeId = _annualTypeId, Amount = 25 },
                new LeaveSchemeEntitlement { LeaveTypeId = _annualTypeId, Amount = 30 },
            ]));

        Assert.Equal(LeaveSchemeOutcome.DuplicateLeaveType, result.Outcome);
    }

    // An entitlement naming a type the tenant does not have is a line nobody can ever
    // spend, and it would read on screen as a blank row with a number beside it.
    [SkippableFact]
    public async Task AnEntitlementForAnUnknownLeaveTypeIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(entitlements:
            [
                new LeaveSchemeEntitlement { LeaveTypeId = Guid.NewGuid(), Amount = 25 },
            ]));

        Assert.Equal(LeaveSchemeOutcome.UnknownLeaveType, result.Outcome);
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(13)]
    public async Task ALeaveYearOutsideTheTwelveMonthsIsRefused(int month)
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(leaveYearStartMonth: month));

        Assert.Equal(LeaveSchemeOutcome.InvalidLeaveYearStart, result.Outcome);
    }

    // A scheme whose leave year disagrees with the company's is refused rather than
    // half-applied.
    //
    // Leave requests and carry-over rows are filed against the company leave year, so a
    // scheme measuring its allowance over a different twelve months would hand out days
    // that never line up with the ones spent out of them — a balance wrong by however
    // far apart the two years are, with nothing on screen to say so. The message names
    // the month to use, because the fix is in company settings rather than on the form
    // somebody is looking at.
    [SkippableFact]
    public async Task ASchemeWhoseLeaveYearDisagreesWithTheCompanysIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(leaveYearStartMonth: 4));

        Assert.Equal(LeaveSchemeOutcome.LeaveYearMismatch, result.Outcome);
        Assert.Equal("1", result.Offending);
    }

    // And the other way round: once the company runs April to March, a scheme saying
    // April is the one that is accepted and January is refused.
    [SkippableFact]
    public async Task TheCompanysOwnLeaveYearIsTheOneASchemeMustUse()
    {
        ServiceProvider provider = await ArrangeAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Tenant tenant = await seed.Tenants
                .IgnoreQueryFilters()
                .FirstAsync(row => row.Id == _tenantId);

            tenant.Settings = tenant.Settings with { LeaveYearStartMonth = 4 };

            await seed.SaveChangesAsync();
        }

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        Assert.Equal(
            LeaveSchemeOutcome.LeaveYearMismatch,
            (await schemes.CreateAsync(Standard(leaveYearStartMonth: 1))).Outcome);

        LeaveSchemeResult accepted = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(leaveYearStartMonth: 4));

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());
    }

    // Zero divides by zero in every pro-rata and every weeks-to-days conversion. A week
    // longer than a week actually is makes every part-time ratio read low instead — an
    // eight-day week quietly docks a five-day employee a day and a half of leave, and
    // nothing about the resulting figure looks wrong.
    [SkippableTheory]
    [InlineData(0, 37.5)]
    [InlineData(5, 0)]
    [InlineData(8, 37.5)]
    [InlineData(5, 200)]
    [InlineData(-1, 37.5)]
    public async Task AnImpossibleFullTimeWeekIsRefused(decimal days, decimal hours)
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(fullTimeDaysPerWeek: days, fullTimeWeeklyHours: hours));

        Assert.Equal(LeaveSchemeOutcome.InvalidFullTimeBasis, result.Outcome);
    }

    // A scheme that grants nothing can be saved as a draft and not activated: somebody
    // building one has to be able to save half of it, and enrolling people on an
    // entitlement of nothing is a different matter.
    [SkippableFact]
    public async Task ASchemeGrantingNothingCanBeDraftedButNotActivated()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        LeaveSchemeResult draft = await schemes.CreateAsync(
            Standard(name: "Half-built scheme", status: LeaveSchemeStatus.Draft, entitlements: []));

        Assert.True(draft.Succeeded, draft.Outcome.ToString());

        LeaveSchemeResult activated = await Resolve<ILeaveSchemeService>(provider)
            .UpdateAsync(
                draft.Scheme!.Id,
                Standard(
                    name: "Half-built scheme",
                    status: LeaveSchemeStatus.Active,
                    entitlements: []));

        Assert.Equal(LeaveSchemeOutcome.NoEntitlements, activated.Outcome);
    }

    [SkippableFact]
    public async Task ASchemeWithNoNameIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(Standard(name: "   "));

        Assert.Equal(LeaveSchemeOutcome.NameRequired, result.Outcome);
    }

    // ── editing ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task EditingReplacesTheEntitlementsRatherThanMergingThem()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Resolve<ILeaveSchemeService>(provider).CreateAsync(Standard()))
            .Scheme!.Id;

        LeaveSchemeResult updated = await Resolve<ILeaveSchemeService>(provider)
            .UpdateAsync(id, Standard(annualDays: 30, carryOverMax: 0, entitlements:
            [
                new LeaveSchemeEntitlement { LeaveTypeId = _annualTypeId, Amount = 30 },
                new LeaveSchemeEntitlement { LeaveTypeId = _sickTypeId, Amount = 10 },
            ]));

        Assert.True(updated.Succeeded, updated.Outcome.ToString());
        Assert.Equal(2, updated.Scheme!.Entitlements.Count);

        LeaveSchemeDto? read = await Resolve<ILeaveSchemeService>(provider).GetAsync(id);

        Assert.Equal(2, read!.Entitlements.Count);
        Assert.Equal(30m, read.Entitlements.Single(e => e.LeaveTypeId == _annualTypeId).Amount);
    }

    // The name check has to exclude the scheme being edited, or saving a form without
    // touching the name refuses itself.
    [SkippableFact]
    public async Task ASchemeCanBeSavedWithoutChangingItsOwnName()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Resolve<ILeaveSchemeService>(provider).CreateAsync(Standard()))
            .Scheme!.Id;

        LeaveSchemeResult updated = await Resolve<ILeaveSchemeService>(provider)
            .UpdateAsync(id, Standard(annualDays: 26));

        Assert.True(updated.Succeeded, updated.Outcome.ToString());
        Assert.Equal(26m, Assert.Single(updated.Scheme!.Entitlements).Amount);
    }

    [SkippableFact]
    public async Task EditingASchemeThatDoesNotExistIsNotFound()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .UpdateAsync(Guid.NewGuid(), Standard());

        Assert.Equal(LeaveSchemeOutcome.NotFound, result.Outcome);
    }

    // ── enrolment ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnEmployeeIsCoveredByTheSchemeTheyAreEnrolledOn()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Resolve<ILeaveSchemeService>(provider).CreateAsync(Standard()))
            .Scheme!.Id;

        Assert.True((await Resolve<ILeaveSchemeService>(provider).AssignAsync(
            new AssignLeaveSchemeRequest
            {
                EmployeeId = _employeeId,
                SchemeId = id,
                EffectiveFrom = new DateOnly(2026, 1, 1),
            })).Succeeded);

        EmployeeLeaveSchemeDto? held = await Resolve<ILeaveSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Everything, _employeeId, new DateOnly(2026, 6, 1));

        Assert.NotNull(held);
        Assert.Equal(id, held.Scheme!.Id);
        Assert.Equal(new DateOnly(2026, 1, 1), held.EffectiveFrom);
    }

    // Being on no scheme is not an error and not a missing employee: it means the leave
    // policy's own days-per-year answers for them, which is what keeps a tenant that has
    // never made a scheme working.
    [SkippableFact]
    public async Task AnEmployeeOnNoSchemeAnswersWithNoSchemeRatherThanNotFound()
    {
        ServiceProvider provider = await ArrangeAsync();

        EmployeeLeaveSchemeDto? held = await Resolve<ILeaveSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Everything, _employeeId);

        Assert.NotNull(held);
        Assert.Null(held.Scheme);
        Assert.Equal(Pinned, held.On);
    }

    // Moving somebody closes the enrolment they were on the day before the new one
    // starts. Left open, two schemes would cover the same day and the balance would
    // depend on which row the query happened to return first.
    [SkippableFact]
    public async Task MovingSomebodyClosesTheEnrolmentTheyWereOn()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        Guid first = (await schemes.CreateAsync(Standard())).Scheme!.Id;
        Guid second = (await schemes.CreateAsync(Standard(
            name: "Senior Leadership Scheme", annualDays: 30))).Scheme!.Id;

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = first,
            EffectiveFrom = new DateOnly(2026, 1, 1),
        });

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = second,
            EffectiveFrom = new DateOnly(2026, 7, 1),
        });

        // Last year's question still answers on last year's scheme, which is the whole
        // reason the enrolment is dated rather than a column on the employee.
        EmployeeLeaveSchemeDto? before = await Resolve<ILeaveSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Everything, _employeeId, new DateOnly(2026, 6, 30));

        EmployeeLeaveSchemeDto? after = await Resolve<ILeaveSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Everything, _employeeId, new DateOnly(2026, 7, 1));

        Assert.Equal(first, before!.Scheme!.Id);
        Assert.Equal(new DateOnly(2026, 6, 30), before.EffectiveTo);
        Assert.Equal(second, after!.Scheme!.Id);
        Assert.Null(after.EffectiveTo);
    }

    [SkippableFact]
    public async Task EnrollingSomebodyWhoDoesNotExistIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Resolve<ILeaveSchemeService>(provider).CreateAsync(Standard()))
            .Scheme!.Id;

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .AssignAsync(new AssignLeaveSchemeRequest
            {
                EmployeeId = Guid.NewGuid(),
                SchemeId = id,
            });

        Assert.Equal(LeaveSchemeOutcome.EmployeeNotFound, result.Outcome);
    }

    [SkippableFact]
    public async Task EnrollingSomebodyOnAnArchivedSchemeIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        Guid id = (await schemes.CreateAsync(Standard())).Scheme!.Id;

        Assert.True((await schemes.ArchiveAsync(id)).Succeeded);

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .AssignAsync(new AssignLeaveSchemeRequest
            {
                EmployeeId = _employeeId,
                SchemeId = id,
            });

        Assert.Equal(LeaveSchemeOutcome.Archived, result.Outcome);
    }

    // ── archiving ───────────────────────────────────────────────────────────

    // Refused while anybody is still on it, rather than archived and left to break
    // their balance quietly. Moving them is a decision about their entitlement, not a
    // side effect of tidying a list.
    [SkippableFact]
    public async Task ASchemeWithPeopleOnItCannotBeArchived()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        Guid id = (await schemes.CreateAsync(Standard())).Scheme!.Id;

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = id,
        });

        LeaveSchemeResult result = await Resolve<ILeaveSchemeService>(provider)
            .ArchiveAsync(id);

        Assert.Equal(LeaveSchemeOutcome.StillEnrolled, result.Outcome);
    }

    // A closed enrolment is history, not an obstacle: once somebody has been moved off,
    // the scheme they left can be archived even though the row recording that they were
    // once on it stays.
    [SkippableFact]
    public async Task ASchemePeopleHaveLeftCanBeArchived()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        Guid first = (await schemes.CreateAsync(Standard())).Scheme!.Id;
        Guid second = (await schemes.CreateAsync(Standard(
            name: "Senior Leadership Scheme", annualDays: 30))).Scheme!.Id;

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = first,
            EffectiveFrom = new DateOnly(2026, 1, 1),
        });

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = second,
            EffectiveFrom = new DateOnly(2026, 7, 1),
        });

        Assert.True((await Resolve<ILeaveSchemeService>(provider).ArchiveAsync(first))
            .Succeeded);
    }

    // ── reach ───────────────────────────────────────────────────────────────

    // An employee's scheme is their entitlement package, so reading somebody else's is
    // as much a fact about them as their balance. SelfServicePolicy hands every signed-in
    // employee View on the leave module at Self scope, which passes the permission check
    // and narrows nothing — so the narrowing has to happen here.
    [SkippableFact]
    public async Task AnEmployeeCannotReadAColleaguesScheme()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        Guid id = (await schemes.CreateAsync(Standard())).Scheme!.Id;

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _colleagueId,
            SchemeId = id,
        });

        EmployeeLeaveSchemeDto? held = await Resolve<ILeaveSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Themselves(_employeeId), _colleagueId);

        Assert.Null(held);
    }

    [SkippableFact]
    public async Task AnEmployeeCanReadTheirOwnScheme()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        Guid id = (await schemes.CreateAsync(Standard())).Scheme!.Id;

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = id,
        });

        EmployeeLeaveSchemeDto? held = await Resolve<ILeaveSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Themselves(_employeeId), _employeeId);

        Assert.NotNull(held);
        Assert.Equal(id, held.Scheme!.Id);
    }

    // ── the list ────────────────────────────────────────────────────────────

    // How many people are on each, so the list screen can say so before somebody tries
    // to archive one and is refused for a reason they could not see coming.
    [SkippableFact]
    public async Task TheListSaysHowManyPeopleAreOnEachScheme()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        Guid id = (await schemes.CreateAsync(Standard())).Scheme!.Id;

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = id,
        });

        await schemes.AssignAsync(new AssignLeaveSchemeRequest
        {
            EmployeeId = _colleagueId,
            SchemeId = id,
        });

        IReadOnlyList<LeaveSchemeDto> listed = await Resolve<ILeaveSchemeService>(provider)
            .ListAsync();

        Assert.Equal(
            2,
            listed.Single(scheme => scheme.Id == id).EnrolledCount);

        // And the seeded starter schemes show nobody, which is the point of seeding them
        // unenrolled: a count that appeared without anybody deciding is a count nobody
        // can explain.
        Assert.All(
            listed.Where(scheme => scheme.Id != id),
            scheme => Assert.Equal(0, scheme.EnrolledCount));
    }

    // Archived schemes stay listed, because an employee's past year may still resolve to
    // one. They sort last, so the list reads as the schemes somebody works with followed
    // by the ones they no longer do.
    [SkippableFact]
    public async Task ArchivedSchemesStayListedAtTheEnd()
    {
        ServiceProvider provider = await ArrangeAsync();

        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        // Named so that alphabetical order alone would put the archived one first. If
        // the status did not sort ahead of the name, "Alpha" would lead the list.
        Guid gone = (await schemes.CreateAsync(Standard(name: "Alpha Scheme"))).Scheme!.Id;

        await schemes.CreateAsync(Standard(name: "Zulu Scheme"));

        Assert.True((await schemes.ArchiveAsync(gone)).Succeeded);

        IReadOnlyList<LeaveSchemeDto> listed = await Resolve<ILeaveSchemeService>(provider)
            .ListAsync();

        LeaveSchemeDto archived = listed.Single(scheme => scheme.Id == gone);

        Assert.Equal(LeaveSchemeStatus.Archived, archived.Status);

        // Still listed, because an employee's past year may still resolve to it — and
        // last, after everything somebody is working with.
        Assert.Equal(listed.Count - 1, listed.ToList().IndexOf(archived));
        Assert.Contains(listed, scheme => scheme.Name == "Zulu Scheme");
    }

    // ── which version you are looking at ──────────────────────────────────────

    [SkippableFact]
    public async Task ASchemeSaysWhichVersionYouAreLookingAt()
    {
        ServiceProvider provider = await ArrangeAsync();
        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        LeaveSchemeDto created = (await schemes.CreateAsync(Standard())).Scheme!;

        Assert.False(string.IsNullOrWhiteSpace(created.RowVersion));

        // On the list as well as the single read, because the scheme form opens from a
        // list row without loading the record again.
        LeaveSchemeDto listed = (await schemes.ListAsync())
            .Single(scheme => scheme.Id == created.Id);

        Assert.Equal(created.RowVersion, listed.RowVersion);
        Assert.Equal(created.RowVersion, (await schemes.GetAsync(created.Id))!.RowVersion);
    }

    // Every figure in a scheme ends up on somebody's balance, so a save that silently
    // put back an allowance HR had just corrected is a wrong number nobody can see.
    [SkippableFact]
    public async Task SavingASchemeAgainstAVersionThatHasMovedOnIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();
        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        LeaveSchemeDto created = (await schemes.CreateAsync(Standard())).Scheme!;

        // Somebody else gets there first.
        LeaveSchemeResult theirs = await schemes.UpdateAsync(
            created.Id,
            Standard(annualDays: 28) with { RowVersion = created.RowVersion });

        Assert.True(theirs.Succeeded, theirs.Outcome.ToString());
        Assert.NotEqual(created.RowVersion, theirs.Scheme!.RowVersion);

        // And the form that was open before they did.
        Assert.Equal(
            LeaveSchemeOutcome.StaleVersion,
            (await schemes.UpdateAsync(
                created.Id,
                Standard(annualDays: 20) with { RowVersion = created.RowVersion }))
                .Outcome);

        // Their twenty-eight days stand.
        Assert.Equal(
            28,
            (await schemes.GetAsync(created.Id))!.Entitlements
                .Single(rule => rule.LeaveTypeId == _annualTypeId).Amount);
    }

    [SkippableFact]
    public async Task ASchemeSaveWithNoVersionIsStillAccepted()
    {
        ServiceProvider provider = await ArrangeAsync();
        ILeaveSchemeService schemes = Resolve<ILeaveSchemeService>(provider);

        LeaveSchemeDto created = (await schemes.CreateAsync(Standard())).Scheme!;

        Assert.True((await schemes.UpdateAsync(created.Id, Standard(annualDays: 28))).Succeeded);
    }
}
