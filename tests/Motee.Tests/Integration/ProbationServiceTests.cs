using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Probation against real records.
//
// The arithmetic is settled in ProbationTests without a database. What is pinned here is
// everything between the records and it: that the baseline comes from the employment
// type the company actually seeded, that an extension overrides it without touching the
// company's setting, and that a caller who cannot see somebody cannot extend them.
[Collection(PostgresCollection.Name)]
public class ProbationServiceTests(PostgresFixture fixture)
{
    // Four months into a six-month probation that started on 1 March 2026.
    private static readonly DateOnly Pinned = new(2026, 6, 12);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _adaId;
    private Guid _lagosId;
    private Guid _londonId;

    private async Task<ServiceProvider> ArrangeAsync(
        EmployeeStatus status = EmployeeStatus.Probation,
        DateOnly? startDate = null)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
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
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _lagosId = Guid.NewGuid();
        _londonId = Guid.NewGuid();
        _adaId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Branches.Add(Branch(_lagosId, "Lagos Island", "LGI"));
            seed.Branches.Add(Branch(_londonId, "London Bridge", "LDN"));

            seed.Employees.Add(new Employee
            {
                Id = _adaId,
                TenantId = _tenantId,
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                JobTitle = "Analyst",
                BranchId = _lagosId,
                EmploymentType = EmploymentType.FullTime,
                Status = status,
                StartDate = startDate ?? new DateOnly(2026, 3, 1),
                OnboardingMethod = OnboardingMethod.Manual,
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private Branch Branch(Guid id, string name, string code) => new()
    {
        Id = id,
        TenantId = _tenantId,
        Name = name,
        Code = code,
        CreatedAt = _clock.GetUtcNow(),
        UpdatedAt = _clock.GetUtcNow(),
    };

    private static IProbationService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IProbationService>();

    private static ExtendProbationRequest To(DateOnly date, string reason = "Objectives not met") =>
        new() { NewEndDate = date, Reason = reason };

    // The company's own setting, not a number this module keeps: Full-time seeds six
    // months, and the baseline is their start date plus that.
    [SkippableFact]
    public async Task TheBaselineComesFromTheSeededEmploymentType()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        ProbationDto probation = (await Service(provider).GetAsync(Viewer.Everything, _adaId))!;

        Assert.Equal(new DateOnly(2026, 9, 1), probation.BaselineEndDate);
        Assert.Equal(new DateOnly(2026, 9, 1), probation.EndDate);
        Assert.True(probation.OnProbation);
        Assert.Equal(81, probation.DaysRemaining);
        Assert.Equal("Ada Okafor", probation.EmployeeName);
        Assert.Empty(probation.Extensions);
    }

    [SkippableFact]
    public async Task AnExtensionMovesTheDateAndIsRecordedWithItsReason()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        ProbationResult result = await Service(provider).ExtendAsync(
            Viewer.Everything, _adaId, To(new DateOnly(2026, 12, 1), "Objectives not yet met"));

        Assert.True(result.Succeeded, result.Refusal.ToString());

        ProbationDto probation = result.Probation!;

        Assert.Equal(new DateOnly(2026, 12, 1), probation.EndDate);

        // The company's own setting is untouched, so the baseline still reads as it was.
        Assert.Equal(new DateOnly(2026, 9, 1), probation.BaselineEndDate);

        ProbationExtensionDto extension = Assert.Single(probation.Extensions);

        Assert.Equal(new DateOnly(2026, 9, 1), extension.PreviousEndDate);
        Assert.Equal(new DateOnly(2026, 12, 1), extension.NewEndDate);
        Assert.Equal("Objectives not yet met", extension.Reason);
        Assert.Equal(_ownerUserId, extension.DecidedByUserId);
        Assert.Equal("Owner Okafor", extension.DecidedBy);
    }

    // Extended more than once, which is the reason this is a table and not a column. The
    // first extension is still readable after the second.
    [SkippableFact]
    public async Task ASecondExtensionKeepsTheFirstOne()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Service(provider).ExtendAsync(
            Viewer.Everything, _adaId, To(new DateOnly(2026, 12, 1), "First concern"));

        ProbationResult second = await Service(provider).ExtendAsync(
            Viewer.Everything, _adaId, To(new DateOnly(2027, 3, 1), "Still not there"));

        Assert.True(second.Succeeded, second.Refusal.ToString());

        ProbationDto probation = second.Probation!;

        Assert.Equal(new DateOnly(2027, 3, 1), probation.EndDate);
        Assert.Equal(2, probation.Extensions.Count);

        // Newest first.
        Assert.Equal(new DateOnly(2027, 3, 1), probation.Extensions[0].NewEndDate);
        Assert.Equal(new DateOnly(2026, 12, 1), probation.Extensions[0].PreviousEndDate);
        Assert.Equal("First concern", probation.Extensions[1].Reason);
        Assert.Equal(new DateOnly(2026, 9, 1), probation.Extensions[1].PreviousEndDate);
    }

    // The company's own probation length is read at the time, not frozen into the
    // extension. What is frozen is what the extension said it extended.
    [SkippableFact]
    public async Task ChangingTheCompanysLengthDoesNotRewriteAnExtensionsHistory()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Service(provider).ExtendAsync(
            Viewer.Everything, _adaId, To(new DateOnly(2026, 12, 1)));

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            EmploymentTypeConfig config = await seed.EmploymentTypeConfigs
                .FirstAsync(row => row.Kind == EmploymentType.FullTime && row.IsActive);

            config.ProbationMonths = 3;

            await seed.SaveChangesAsync();
        }

        ProbationDto probation = (await Service(provider).GetAsync(Viewer.Everything, _adaId))!;

        // The baseline follows the company, which is why it is derived.
        Assert.Equal(new DateOnly(2026, 6, 1), probation.BaselineEndDate);

        // The extension says what it said on the day it was made.
        Assert.Equal(new DateOnly(2026, 9, 1), probation.Extensions[0].PreviousEndDate);
        Assert.Equal(new DateOnly(2026, 12, 1), probation.EndDate);
    }

    [SkippableFact]
    public async Task SomebodyAlreadyConfirmedInPostCannotBeExtended()
    {
        await using ServiceProvider provider = await ArrangeAsync(EmployeeStatus.Active);

        Assert.Equal(
            ProbationRefusal.NotOnProbation,
            (await Service(provider).ExtendAsync(
                Viewer.Everything, _adaId, To(new DateOnly(2026, 12, 1)))).Refusal);
    }

    [SkippableFact]
    public async Task AProbationWithNoStartDateCannotBeExtended()
    {
        await using ServiceProvider provider = await ArrangeAsync(startDate: null);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee ada = await seed.Employees.FirstAsync(row => row.Id == _adaId);
            ada.StartDate = null;
            await seed.SaveChangesAsync();
        }

        Assert.Equal(
            ProbationRefusal.NoStartDate,
            (await Service(provider).ExtendAsync(
                Viewer.Everything, _adaId, To(new DateOnly(2026, 12, 1)))).Refusal);
    }

    [SkippableFact]
    public async Task AnExtensionWithNoReasonIsRefusedAndNothingIsWritten()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ProbationRefusal.ReasonRequired,
            (await Service(provider).ExtendAsync(
                Viewer.Everything, _adaId, To(new DateOnly(2026, 12, 1), "   "))).Refusal);

        ProbationDto probation = (await Service(provider).GetAsync(Viewer.Everything, _adaId))!;

        Assert.Empty(probation.Extensions);
        Assert.Equal(new DateOnly(2026, 9, 1), probation.EndDate);
    }

    [SkippableFact]
    public async Task MovingTheDateBackIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ProbationRefusal.NotAnExtension,
            (await Service(provider).ExtendAsync(
                Viewer.Everything, _adaId, To(new DateOnly(2026, 7, 1)))).Refusal);
    }

    [SkippableFact]
    public async Task PastTheTwoYearCeilingIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ProbationRefusal.TooLong,
            (await Service(provider).ExtendAsync(
                Viewer.Everything,
                _adaId,
                To(new DateOnly(2026, 3, 1).AddMonths(Probation.LongestMonths).AddDays(1))))
                .Refusal);
    }

    // Holding the employees key says the caller may read employees, not whose. Out of
    // reach answers the same as not employed here, on both the read and the write.
    [SkippableFact]
    public async Task ACallerWhoCannotSeeThemIsToldNothing()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Viewer london = Viewer.Of(DataScope.Branches(_londonId), null);

        Assert.Null(await Service(provider).GetAsync(london, _adaId));

        Assert.Equal(
            ProbationRefusal.EmployeeNotFound,
            (await Service(provider).ExtendAsync(london, _adaId, To(new DateOnly(2026, 12, 1))))
                .Refusal);
    }

    [SkippableFact]
    public async Task ACallerAtTheirOwnSiteReadsAndExtendsIt()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Viewer lagos = Viewer.Of(DataScope.Branches(_lagosId), null);

        Assert.NotNull(await Service(provider).GetAsync(lagos, _adaId));

        Assert.True(
            (await Service(provider).ExtendAsync(lagos, _adaId, To(new DateOnly(2026, 12, 1))))
                .Succeeded);
    }

    [SkippableFact]
    public async Task AnUnknownEmployeeIsNotFound()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Service(provider).GetAsync(Viewer.Everything, Guid.NewGuid()));

        Assert.Equal(
            ProbationRefusal.EmployeeNotFound,
            (await Service(provider).ExtendAsync(
                Viewer.Everything, Guid.NewGuid(), To(new DateOnly(2026, 12, 1)))).Refusal);
    }

    // Once the date has passed they are no longer on probation, and the days remaining
    // read negative rather than stopping at nought — "eleven days over" is the thing HR
    // are chasing.
    [SkippableFact]
    public async Task OnceTheDateHasPassedTheyAreNoLongerOnIt()
    {
        await using ServiceProvider provider = await ArrangeAsync(
            startDate: new DateOnly(2025, 6, 1));

        ProbationDto probation = (await Service(provider).GetAsync(Viewer.Everything, _adaId))!;

        Assert.Equal(new DateOnly(2025, 12, 1), probation.EndDate);
        Assert.False(probation.OnProbation);
        Assert.True(probation.DaysRemaining < 0);
    }
}
