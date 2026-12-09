using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Health;
using Motee.Application.Organisation;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Health;
using Motee.Domain.Organisation;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// What a sick-pay scheme's settings actually change.
//
// The schemes shipped with every field the client's builder offers, and six of them were
// stored, returned on a read, and read by nothing. A company could set "return-to-work
// interview: never" and get one on every absence; set self-certification to three days and
// still have the statutory seven applied. A setting that is accepted and ignored is worse
// than one that is missing, because the screen confirms it was saved.
//
// Two of the six are wired here, and both work the same way: the service held a constant
// with a comment saying "until schemes exist", and the rule itself already lived in the
// domain. So this is not new behaviour — it is the existing rule reading the enrolment
// instead of a literal.
//
// The fallback is the part worth most care. Nobody is enrolled on anything in a new
// tenant: the seeder creates the country's starter schemes with IsSystem = true and no
// enrolments. So an employee on no scheme has to keep behaving exactly as before, or this
// change quietly switches return-to-work interviews off for every existing company.
[Collection(PostgresCollection.Name)]
public class SicknessSchemeEffectTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;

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
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _employeeId = (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = "Ada",
            LastName = "Adeyemi",
            Email = "ada@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2020, 1, 10),
        })).Employee!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ISicknessService Sickness(ServiceProvider provider) =>
        Resolve<ISicknessService>(provider);

    private static SicknessSchemeRequest Scheme(
        ReturnToWorkTrigger returnToWork = ReturnToWorkTrigger.Always,
        int returnToWorkAfterDays = 0,
        int selfCertDays = 7,
        int occupationalHealthAfterDays = 28) => new()
        {
            OccupationalHealthAfterDays = occupationalHealthAfterDays,
            Name = "Company Sick Pay",
            Status = SicknessSchemeStatus.Active,
            Period = EntitlementPeriod.Rolling,
            RollingMonths = 12,
            Unit = EntitlementUnit.ContractedDays,
            FullTimeDaysPerWeek = 5,
            FullTimeWeeklyHours = 40,
            ReturnToWork = returnToWork,
            ReturnToWorkAfterDays = returnToWorkAfterDays,
            SelfCertDays = selfCertDays,
            Steps =
            [
                new SicknessSchemeStep
                {
                    Label = "Sick at full pay", Amount = 22, PayPercent = 100,
                },
            ],
        };

    private async Task EnrolAsync(ServiceProvider provider, SicknessSchemeRequest request)
    {
        ISicknessSchemeService schemes = Resolve<ISicknessSchemeService>(provider);

        SicknessSchemeResult created = await schemes.CreateAsync(request);

        Assert.True(created.Succeeded, $"{created.Outcome} {created.Offending}");

        SicknessSchemeResult assigned = await schemes.AssignAsync(
            new AssignSicknessSchemeRequest
            {
                EmployeeId = _employeeId,
                SchemeId = created.Scheme!.Id,
                EffectiveFrom = new DateOnly(2026, 1, 1),
            });

        Assert.True(assigned.Succeeded, assigned.Outcome.ToString());
    }

    // An absence that has already ended, which is what opens a return-to-work.
    private async Task<SicknessRecordDto> ReturnedAsync(
        ServiceProvider provider,
        DateOnly start,
        DateOnly end)
    {
        SicknessResult reported = await Sickness(provider).ReportAsync(new SicknessRequest
        {
            EmployeeId = _employeeId,
            StartDate = start,
            EndDate = end,
            Reason = SicknessReason.ColdOrFlu,
        });

        Assert.True(reported.Succeeded, $"{reported.Outcome} {reported.Refusal}");

        // Reported absences wait for approval where a chain exists and stay awaiting
        // where none does, so the record is approved directly — the return-to-work only
        // opens for an absence that counts.
        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            SicknessRecord record = await seed.SicknessRecords
                .FirstAsync(row => row.Id == reported.Record!.Id);

            record.ApprovalStatus = SicknessApprovalStatus.Approved;

            await seed.SaveChangesAsync();
        }

        // Re-read through the service so the derived fields are the ones a screen sees.
        return (await Sickness(provider).GetAsync(reported.Record!.Id, Viewer.Everything))!;
    }

    // ── the return-to-work trigger ──────────────────────────────────────────

    // The fallback, and the most important test here. Nobody is enrolled on anything in a
    // new tenant, so if this changed, every existing company would silently stop getting
    // return-to-work interviews — a safeguarding step, switched off by a refactor.
    [SkippableFact]
    public async Task WithNoSchemeAnInterviewIsStillRequired()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReturnedAsync(
            provider, Today.AddDays(-3), Today.AddDays(-1));

        Assert.True(record.ReturnToWork.InterviewRequired);
    }

    [SkippableFact]
    public async Task ASchemeThatNeverWantsAnInterviewDoesNotGetOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(returnToWork: ReturnToWorkTrigger.Never));

        SicknessRecordDto record = await ReturnedAsync(
            provider, Today.AddDays(-3), Today.AddDays(-1));

        Assert.False(record.ReturnToWork.InterviewRequired);

        // The return-to-work itself still opens. "No interview required" is not "no
        // return to work": somebody is still coming back, and the record is what says
        // they did.
        Assert.Equal(RtwStatus.Pending, record.ReturnToWork.Status);
    }

    // Below the threshold, so no interview — the case the setting exists for.
    [SkippableFact]
    public async Task ASchemeWithAThresholdSkipsAShortAbsence()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(
            returnToWork: ReturnToWorkTrigger.AfterDays, returnToWorkAfterDays: 5));

        // Two days off.
        SicknessRecordDto record = await ReturnedAsync(
            provider, Today.AddDays(-2), Today.AddDays(-1));

        Assert.False(record.ReturnToWork.InterviewRequired);
    }

    [SkippableFact]
    public async Task ASchemeWithAThresholdWantsOneForALongAbsence()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(
            returnToWork: ReturnToWorkTrigger.AfterDays, returnToWorkAfterDays: 5));

        // Ten days off, comfortably past the threshold.
        SicknessRecordDto record = await ReturnedAsync(
            provider, Today.AddDays(-11), Today.AddDays(-1));

        Assert.True(record.ReturnToWork.InterviewRequired);
    }

    [SkippableFact]
    public async Task ASchemeThatAlwaysWantsOneGetsOneForOneDayOff()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(returnToWork: ReturnToWorkTrigger.Always));

        SicknessRecordDto record = await ReturnedAsync(
            provider, Today.AddDays(-1), Today.AddDays(-1));

        Assert.True(record.ReturnToWork.InterviewRequired);
    }

    // ── self-certification ──────────────────────────────────────────────────

    // Seven calendar days is the UK statutory position and the fallback for anybody on no
    // scheme, so this pins the default alongside the override below it.
    [SkippableFact]
    public async Task WithNoSchemeSelfCertificationLastsTheStatutorySevenDays()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Five days off: inside seven, so a self-certificate still covers it.
        SicknessRecordDto shorter = await ReturnedAsync(
            provider, Today.AddDays(-5), Today.AddDays(-1));

        Assert.NotEqual(FitNoteStatus.Awaiting, shorter.FitNoteStatus);
    }

    [SkippableFact]
    public async Task ASchemeCanShortenSelfCertification()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(selfCertDays: 3));

        // Five days off. Inside the statutory seven and past this company's three, so
        // the answer differs from the test above it — which is the whole point.
        SicknessRecordDto record = await ReturnedAsync(
            provider, Today.AddDays(-5), Today.AddDays(-1));

        Assert.Equal(FitNoteStatus.Awaiting, record.FitNoteStatus);
    }

    [SkippableFact]
    public async Task ASchemeCanLengthenSelfCertification()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(selfCertDays: 14));

        // Ten days off: past the statutory seven, inside this company's fourteen.
        SicknessRecordDto record = await ReturnedAsync(
            provider, Today.AddDays(-10), Today.AddDays(-1));

        Assert.NotEqual(FitNoteStatus.Awaiting, record.FitNoteStatus);
    }

    // ── the occupational health threshold ───────────────────────────────────
    //
    // OhStages is covered as a pure function in OhStageTests. What these add is
    // that the scheme reaches it: the setting has to travel from the enrolment
    // through OhService into the case a screen reads, and a threshold honoured
    // in the domain and dropped in the service is the defect being fixed.

    private async Task<OhCaseDto> MonitoredCaseAsync(ServiceProvider provider, int absenceDays)
    {
        OhResult raised = await Resolve<IOhService>(provider).RaiseAsync(new OhReferralRequest
        {
            EmployeeId = _employeeId,
            AbsenceStartDate = Today.AddDays(-absenceDays),
        });

        Assert.True(raised.Succeeded, raised.Outcome.ToString());

        // Re-read rather than trusting the create response, so the assertion is
        // against what a screen opening the case would be served.
        return (await Resolve<IOhService>(provider).CaseAsync(raised.Case!.Id, Viewer.Everything))!;
    }

    [SkippableFact]
    public async Task ASchemeCanBringTheOhThresholdForward()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(occupationalHealthAfterDays: 14));

        // Twenty days: past this company's fourteen, inside the statutory
        // twenty-eight. So the answer differs from the default, which is the
        // only way to tell the setting was read.
        OhCaseDto board = await MonitoredCaseAsync(provider, absenceDays: 20);

        Assert.Equal(OhStage.ThresholdReached, board.Stage);
        Assert.Contains("14 days", board.NextAction!.Label);
    }

    [SkippableFact]
    public async Task ASchemeCanPushTheOhThresholdBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(occupationalHealthAfterDays: 60));

        OhCaseDto board = await MonitoredCaseAsync(provider, absenceDays: 40);

        Assert.Equal(OhStage.Monitoring, board.Stage);
    }

    [SkippableFact]
    public async Task WithNoSchemeTheOhThresholdIsStatutory()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        OhCaseDto past = await MonitoredCaseAsync(provider, absenceDays: 30);

        Assert.Equal(OhStage.ThresholdReached, past.Stage);
        Assert.Contains("28 days", past.NextAction!.Label);
    }

    // The tally the board's header leads with. It counts by stage, so a company
    // that shortened its threshold should see the number move.
    [SkippableFact]
    public async Task TheUnreferredTallyCountsAgainstTheSchemeThreshold()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(occupationalHealthAfterDays: 14));

        await MonitoredCaseAsync(provider, absenceDays: 20);

        OhTally tally = await Resolve<IOhService>(provider).SummaryAsync(Viewer.Everything);

        Assert.Equal(1, tally.PastThresholdUnreferred);
    }

    // The candidates list is the one that cannot be produced from referrals at
    // all — an absence nobody has raised a case for. Its SQL fetches by the
    // widest threshold any scheme asks for and narrows per person afterwards,
    // so a shortened threshold has to surface somebody the statutory one would
    // still be watching.
    [SkippableFact]
    public async Task AShortenedThresholdSurfacesACandidateEarly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(occupationalHealthAfterDays: 14));

        // Still off, so no return date. Twenty days in.
        SicknessResult reported = await Sickness(provider).ReportAsync(new SicknessRequest
        {
            EmployeeId = _employeeId,
            StartDate = Today.AddDays(-20),
            Reason = SicknessReason.ColdOrFlu,
        });

        Assert.True(reported.Succeeded, $"{reported.Outcome} {reported.Refusal}");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            SicknessRecord record = await seed.SicknessRecords
                .FirstAsync(row => row.Id == reported.Record!.Id);

            record.ApprovalStatus = SicknessApprovalStatus.Approved;

            await seed.SaveChangesAsync();
        }

        IReadOnlyList<OhCandidateDto> candidates =
            await Resolve<IOhService>(provider).CandidatesAsync(Viewer.Everything);

        OhCandidateDto mine = Assert.Single(candidates);

        Assert.Equal(_employeeId, mine.EmployeeId);

        // Counted from fourteen, not twenty-eight.
        Assert.Equal(6, mine.DaysPastThreshold);
    }
}
