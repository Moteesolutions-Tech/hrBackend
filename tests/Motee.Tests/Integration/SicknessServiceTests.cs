using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Sickness;
using Motee.Domain.Approvals;
using Motee.Domain.Audit;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Domain.Organisation;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Absence records end to end.
//
// Three things here are worth more than the rest. The fit-note clock has to
// move on its own, because nothing in the product will go back and edit a
// record that has simply gone on longer than expected. The medical redaction
// has to hold, because the consequence of getting it wrong is a manager
// reading a colleague's mental-health disclosure. And the Bradford score has
// to come out of the database the same as it comes out of the arithmetic —
// the unit tests prove the formula, these prove the plumbing feeds it the
// right work pattern and the right holidays.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class SicknessServiceTests(PostgresFixture fixture)
{
    // A Tuesday, chosen so the week either side is ordinary.
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _engineeringId;
    private Guid _salesId;

    private Guid _caraId;
    private Guid _bolaId;
    private Guid _deleId;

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
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        IDepartmentService departments = Resolve<IDepartmentService>(provider);

        _engineeringId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        _caraId = await HireAsync(provider, "Cara", _engineeringId);
        _bolaId = await HireAsync(provider, "Bola", _engineeringId, managerId: _caraId);
        _deleId = await HireAsync(provider, "Dele", _salesId);

        return provider;
    }

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid departmentId,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2022, 1, 10),
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ISicknessService Sickness(ServiceProvider provider) =>
        Resolve<ISicknessService>(provider);

    // ── whose absences a caller may see ─────────────────────────────────────
    //
    // The register already decides *what* is shown: canViewMedical is resolved at the API
    // edge from this module's data scope, and without it the clinical category and the
    // employee's own words are withheld. What it did not decide was *whose* — every read
    // returned the whole company, so a line manager scoped to their own team could list
    // every absence in the business and read any one of them by id. Withholding the
    // reason is not much comfort when the dates, the person and the Bradford score are
    // all there.
    //
    // Cara manages Bola. Dele is in Sales and reports to nobody here, so Dele's absence
    // is the one that must not appear.

    private static Viewer Managing(Guid employeeId) =>
        Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, employeeId);

    [SkippableFact]
    public async Task AManagerListsOnlyTheirOwnReportsAbsences()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(_bolaId));
        await ReportedAsync(provider, Illness(_deleId));

        // Both are there for somebody who may see the company.
        Assert.Equal(
            2,
            (await Sickness(provider).ListAsync(
                new SicknessQuery(), Viewer.Everything, canViewMedical: true)).TotalItems);

        PagedResult<SicknessRecordDto> theirs = await Sickness(provider).ListAsync(
            new SicknessQuery(), Managing(_caraId), canViewMedical: false);

        Assert.Equal(_bolaId, Assert.Single(theirs.Items).EmployeeId);
    }

    [SkippableFact]
    public async Task AManagerCannotReadAnAbsenceOutsideTheirReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto elsewhere = await ReportedAsync(provider, Illness(_deleId));

        // Not found rather than refused: "you may not see this" confirms the absence
        // exists, which on a sickness record is most of what somebody fishing wanted.
        Assert.Null(await Sickness(provider).GetAsync(
            elsewhere.Id, Managing(_caraId), canViewMedical: false));

        // And asking for the medical view is no way round it.
        Assert.Null(await Sickness(provider).GetAsync(
            elsewhere.Id, Managing(_caraId), canViewMedical: true));
    }

    // The Bradford score gets quoted at people in meetings, so who may ask for somebody
    // else's is exactly as sensitive as the absences it is computed from.
    [SkippableFact]
    public async Task AManagerCannotScoreSomebodyOutsideTheirReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(_deleId));

        BradfordDto theirs = await Sickness(provider).BradfordAsync(_bolaId, Managing(_caraId));
        BradfordDto elsewhere = await Sickness(provider).BradfordAsync(_deleId, Managing(_caraId));

        // Their own report scores normally; somebody else's reads as nothing recorded
        // rather than as a score they were not entitled to ask for.
        Assert.Equal(_bolaId, theirs.EmployeeId);
        Assert.Equal(0, elsewhere.Score);
        Assert.Equal(0, elsewhere.Spells);
    }

    private SicknessRequest Illness(
        Guid? employeeId = null,
        string start = "2026-06-29",
        string? end = null,
        SicknessKind kind = SicknessKind.Sickness,
        string? detail = "Streaming cold, lost my voice") => new()
        {
            EmployeeId = employeeId ?? _bolaId,
            Kind = kind,
            StartDate = DateOnly.Parse(start),
            EndDate = end is null ? null : DateOnly.Parse(end),
            Reason = SicknessReason.ColdOrFlu,
            ReasonDetail = detail,
            Source = SicknessSource.Self,
        };

    private static async Task<SicknessRecordDto> ReportedAsync(
        ServiceProvider provider,
        SicknessRequest request)
    {
        SicknessResult result = await Sickness(provider).ReportAsync(request);

        Assert.True(result.Succeeded, result.Outcome.ToString());

        return result.Record!;
    }

    private static Task<SicknessRecordDto?> ReadAsync(
        ServiceProvider provider,
        Guid id,
        bool medical = true) =>
        Sickness(provider).GetAsync(id, Viewer.Everything, medical);

    // ── reporting ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AReportedAbsenceWaitsForApprovalAndIsOngoing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());

        Assert.Equal(SicknessApprovalStatus.AwaitingApproval, record.ApprovalStatus);
        Assert.Equal(AbsenceState.Ongoing, record.AbsenceState);
        Assert.Equal(SicknessSource.Self, record.Source);
        Assert.Equal("Bola Okafor", record.EmployeeName);
        Assert.Equal("Engineering", record.DepartmentName);
        Assert.Equal(_caraId, record.ManagerId);
    }

    // Logged after the fact — somebody off on Monday and back on Wednesday,
    // keyed in on Thursday. The return-to-work opens straight away.
    [SkippableFact]
    public async Task AnAbsenceReportedAfterTheyAreBackOpensTheReturnToWork()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-22", end: "2026-06-24"));

        Assert.Equal(AbsenceState.Returned, record.AbsenceState);
        Assert.Equal(RtwStatus.Pending, record.ReturnToWork.Status);
        Assert.Equal(new DateOnly(2026, 6, 24), record.ReturnToWork.LastSickDay);
    }

    [SkippableFact]
    public async Task AnAbsenceEndingBeforeItStartsIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            SicknessOutcome.EndBeforeStart,
            (await Sickness(provider).ReportAsync(
                Illness(start: "2026-06-24", end: "2026-06-22"))).Outcome);
    }

    [SkippableFact]
    public async Task AnAbsenceForSomebodyWhoDoesNotWorkHereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            SicknessOutcome.EmployeeNotFound,
            (await Sickness(provider).ReportAsync(Illness(employeeId: Guid.NewGuid()))).Outcome);
    }

    // Two records over the same days double every figure and, worse, square
    // the spell count into the Bradford score.
    [SkippableFact]
    public async Task ASecondAbsenceOverTheSameDaysIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-22", end: "2026-06-26"));

        Assert.Equal(
            SicknessOutcome.OverlapsAnother,
            (await Sickness(provider).ReportAsync(
                Illness(start: "2026-06-24", end: "2026-06-29"))).Outcome);
    }

    [SkippableFact]
    public async Task AnAbsenceButtingUpAgainstAnotherIsFine()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-22", end: "2026-06-24"));

        Assert.True((await Sickness(provider).ReportAsync(
            Illness(start: "2026-06-25", end: "2026-06-26"))).Succeeded);
    }

    // A cancelled record is not an absence, so it cannot block a corrected one
    // being entered over the same days.
    [SkippableFact]
    public async Task ACancelledAbsenceDoesNotBlockItsReplacement()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto wrong = await ReportedAsync(
            provider, Illness(start: "2026-06-22", end: "2026-06-26"));

        Assert.True((await Sickness(provider).CancelAsync(wrong.Id, "Keyed against the wrong person"))
            .Succeeded);

        Assert.True((await Sickness(provider).ReportAsync(
            Illness(start: "2026-06-22", end: "2026-06-26"))).Succeeded);
    }

    // ── approving ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnAbsenceIsApproved()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());
        SicknessResult approved = await Sickness(provider).ApproveAsync(record.Id);

        Assert.Equal(SicknessApprovalStatus.Approved, approved.Record!.ApprovalStatus);
    }

    [SkippableFact]
    public async Task AnAbsenceAlreadyApprovedIsNotApprovedTwice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());
        await Sickness(provider).ApproveAsync(record.Id);

        SicknessResult again = await Sickness(provider).ApproveAsync(record.Id);

        Assert.Equal(SicknessOutcome.Refused, again.Outcome);
        Assert.Equal(SicknessRefusal.NotAwaitingApproval, again.Refusal);
    }

    [SkippableFact]
    public async Task RejectingAnAbsenceNeedsAReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());

        Assert.Equal(
            SicknessOutcome.ReasonRequired,
            (await Sickness(provider).RejectAsync(record.Id, "  ")).Outcome);
    }

    // ── coming back ─────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task RecordingAReturnClosesTheAbsenceAndOpensTheInterview()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness(start: "2026-06-22"));

        SicknessResult back = await Sickness(provider).ReturnAsync(record.Id, new ReturnRequest
        {
            LastSickDay = new DateOnly(2026, 6, 26),
            ReturnDate = new DateOnly(2026, 6, 29),
        });

        Assert.True(back.Succeeded, back.Outcome.ToString());
        Assert.Equal(AbsenceState.Returned, back.Record!.AbsenceState);
        Assert.Equal(new DateOnly(2026, 6, 26), back.Record.EndDate);
        Assert.Equal(RtwStatus.Pending, back.Record.ReturnToWork.Status);
        Assert.Equal(new DateOnly(2026, 6, 29), back.Record.ReturnToWork.ReturnDate);
    }

    [SkippableFact]
    public async Task AReturnBeforeTheAbsenceStartedIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness(start: "2026-06-22"));

        SicknessResult back = await Sickness(provider).ReturnAsync(
            record.Id, new ReturnRequest { LastSickDay = new DateOnly(2026, 6, 20) });

        Assert.Equal(SicknessRefusal.LastDayBeforeStart, back.Refusal);
    }

    [SkippableFact]
    public async Task AReturnToWorkIsSignedOff()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-22", end: "2026-06-26"));

        SicknessResult done = await Sickness(provider).CompleteReturnToWorkAsync(
            record.Id,
            new ReturnToWorkRequest
            {
                InterviewHeld = true,
                InterviewDate = new DateOnly(2026, 6, 29),
                InterviewerEmployeeId = _caraId,
                SafeToReturn = true,
                Notes = "Phased start agreed for the first week.",
                AdjustmentsRecommended = true,
            });

        Assert.True(done.Succeeded, done.Outcome.ToString());
        Assert.Equal(RtwStatus.Completed, done.Record!.ReturnToWork.Status);
        Assert.True(done.Record.ReturnToWork.AdjustmentsRecommended);
        Assert.Equal("Cara Okafor", done.Record.ReturnToWork.InterviewerName);
        Assert.NotNull(done.Record.ReturnToWork.CompletedAt);
    }

    [SkippableFact]
    public async Task AReturnToWorkIsNotSignedOffWithoutTheSafetyCheck()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-22", end: "2026-06-26"));

        SicknessResult done = await Sickness(provider).CompleteReturnToWorkAsync(
            record.Id, new ReturnToWorkRequest { InterviewHeld = true, SafeToReturn = false });

        Assert.Equal(SicknessRefusal.SafetyNotConfirmed, done.Refusal);
    }

    // ── medical confidentiality ─────────────────────────────────────────────

    // A manager is entitled to know somebody is off. They are not entitled to
    // know it is a mental-health absence, and they are certainly not entitled
    // to the sentence the person typed.
    [SkippableFact]
    public async Task WithoutTheMedicalGrantTheClinicalDetailIsWithheld()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());

        SicknessRecordDto redacted = (await ReadAsync(provider, record.Id, medical: false))!;

        Assert.Null(redacted.Reason);
        Assert.Null(redacted.ReasonDetail);
        Assert.True(redacted.MedicalDetailWithheld);

        // Everything a manager needs to run a team is still there.
        Assert.Equal("Bola Okafor", redacted.EmployeeName);
        Assert.Equal(new DateOnly(2026, 6, 29), redacted.StartDate);
        Assert.Equal(AbsenceState.Ongoing, redacted.AbsenceState);
    }

    // The category, yes: a register that cannot be grouped by reason cannot be managed.
    // The sentence somebody typed, no — not on this read, whatever the caller holds. That
    // is GET /sickness/{id}/medical, which records who asked.
    [SkippableFact]
    public async Task WithTheMedicalGrantTheCategoryIsThereButTheirOwnWordsAreNot()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());
        SicknessRecordDto full = (await ReadAsync(provider, record.Id))!;

        Assert.Equal(SicknessReason.ColdOrFlu, full.Reason);
        Assert.False(full.MedicalDetailWithheld);

        Assert.Null(full.ReasonDetail);

        // And the screen is told there is something behind the other endpoint, so it
        // offers the link only where there is something to read.
        Assert.True(full.HasReasonDetail);
    }

    [SkippableFact]
    public async Task AnAbsenceWithNothingWrittenSaysSo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness(detail: null));

        Assert.False((await ReadAsync(provider, record.Id))!.HasReasonDetail);
    }

    // B33. The access that is logged has to be an access somebody performed. With the
    // detail riding along on every list, the only thing loggable was "HR opened the
    // register", which is not a record of reading anything in particular.
    [SkippableFact]
    public async Task TheirOwnWordsComeBackFromTheirOwnEndpoint()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());

        MedicalDetailDto detail = (await Sickness(provider)
            .MedicalDetailAsync(record.Id, Viewer.Everything))!;

        Assert.Equal("Streaming cold, lost my voice", detail.ReasonDetail);
        Assert.Equal(SicknessReason.ColdOrFlu, detail.Reason);
        Assert.Equal("Bola Okafor", detail.EmployeeName);
        Assert.True(detail.AccessRecorded);
    }

    [SkippableFact]
    public async Task AndReadingThemIsRecorded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());

        await using (MoteeDbContext before = fixture.CreateContext(_tenantId))
        {
            Assert.DoesNotContain(
                await before.AuditEntries.ToListAsync(),
                entry => entry.EntityId == record.Id && entry.Action == AuditAction.View);
        }

        await Sickness(provider).MedicalDetailAsync(record.Id, Viewer.Everything);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        AuditEntry logged = Assert.Single(
            await context.AuditEntries.ToListAsync(),
            entry => entry.EntityId == record.Id && entry.Action == AuditAction.View);

        Assert.Contains("Bola Okafor", logged.Description, StringComparison.Ordinal);
        Assert.Equal("time-payroll.sickness", logged.Module);
    }

    // Out of reach is not found, the same as every other read here. Otherwise an id is a
    // guess away from confirming somebody has a sickness record at all.
    [SkippableFact]
    public async Task AbsenceOutOfReachHasNoMedicalDetailEither()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto elsewhere = await ReportedAsync(
            provider, Illness(employeeId: _deleId));

        Assert.Null(await Sickness(provider)
            .MedicalDetailAsync(elsewhere.Id, Managing(_caraId)));
    }

    // And nothing is logged against a read that answered nothing, or the trail fills with
    // rows saying somebody looked at an absence they never saw.
    [SkippableFact]
    public async Task AndNothingIsLoggedForAReadThatAnsweredNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto elsewhere = await ReportedAsync(
            provider, Illness(employeeId: _deleId));

        await Sickness(provider).MedicalDetailAsync(elsewhere.Id, Managing(_caraId));

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.DoesNotContain(
            await context.AuditEntries.ToListAsync(),
            entry => entry.EntityId == elsewhere.Id && entry.Action == AuditAction.View);
    }

    [SkippableFact]
    public async Task TheListRedactsTheSameWayTheRecordDoes()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness());

        SicknessRecordDto listed = Assert.Single(
            (await Sickness(provider).ListAsync(new SicknessQuery(), Viewer.Everything)).Items);

        Assert.Null(listed.Reason);
        Assert.True(listed.MedicalDetailWithheld);
    }

    // ── their own absences ──────────────────────────────────────────────────

    // B30. The self-service screen filtered the whole company's register in the browser
    // and was gated on the module's View permission to do it — so an employee could
    // report themselves ill and then not see the record, and the only way to let them see
    // it was to hand them everybody else's medical history.
    [SkippableFact]
    public async Task SomebodyCanReadTheirOwnAbsences()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness());
        await ReportedAsync(provider, Illness(employeeId: _deleId, start: "2026-06-22"));

        await SignInAsAsync(provider, _bolaId);

        PagedResult<SicknessRecordDto> mine = await Sickness(provider)
            .ListMineAsync(new SicknessQuery());

        SicknessRecordDto only = Assert.Single(mine.Items);

        Assert.Equal(_bolaId, only.EmployeeId);
    }

    // Their own words, about them, written by them. Withholding them from the person
    // they are about would be theatre.
    [SkippableFact]
    public async Task AndTheirOwnWordsAreTheirsToRead()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness());

        await SignInAsAsync(provider, _bolaId);

        SicknessRecordDto only = Assert.Single(
            (await Sickness(provider).ListMineAsync(new SicknessQuery())).Items);

        Assert.Equal("Streaming cold, lost my voice", only.ReasonDetail);
        Assert.Equal(SicknessReason.ColdOrFlu, only.Reason);
        Assert.False(only.MedicalDetailWithheld);
    }

    // The id is never an argument, so there is no shape of this call that reads somebody
    // else's — but a query naming them has to come back empty rather than ignored.
    [SkippableFact]
    public async Task AskingForSomebodyElsesOnTheirOwnRouteAnswersNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(employeeId: _deleId));

        await SignInAsAsync(provider, _bolaId);

        Assert.Empty((await Sickness(provider)
            .ListMineAsync(new SicknessQuery { EmployeeId = _deleId })).Items);
    }

    // An account on the company that is nobody on the payroll — the owner's shape.
    // Nothing rather than everything.
    [SkippableFact]
    public async Task SomebodyWhoIsNotAnEmployeeHasNoAbsencesOfTheirOwn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness());

        Assert.Empty((await Sickness(provider).ListMineAsync(new SicknessQuery())).Items);
    }

    // A fit note comes from the employee's GP and is chased from the employee, so needing
    // Edit on the whole module to attach one meant emailing it to somebody who had that.
    [SkippableFact]
    public async Task SomebodyCanSendTheirOwnFitNote()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-08"));

        await SignInAsAsync(provider, _bolaId);

        SicknessResult sent = await Sickness(provider).AddMyDocumentAsync(
            record.Id,
            new SicknessDocumentRequest
            {
                Kind = SicknessDocumentKind.FitNote,
                Name = "Fit note",
                ValidFrom = new DateOnly(2026, 6, 8),
                ValidTo = new DateOnly(2026, 7, 8),
            });

        Assert.True(sent.Succeeded, sent.Outcome.ToString());
        Assert.Equal(FitNoteStatus.Received, sent.Record!.FitNoteStatus);
    }

    [SkippableFact]
    public async Task ButNotOntoSomebodyElsesAbsence()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto theirs = await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-06-08"));

        await SignInAsAsync(provider, _bolaId);

        Assert.Equal(
            SicknessOutcome.NotFound,
            (await Sickness(provider).AddMyDocumentAsync(
                theirs.Id,
                new SicknessDocumentRequest
                {
                    Kind = SicknessDocumentKind.FitNote,
                    Name = "Fit note",
                })).Outcome);
    }

    // ── fit notes ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AShortAbsenceIsSelfCertified()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-29", end: "2026-06-30"));

        Assert.Equal(FitNoteStatus.SelfCertified, record.FitNoteStatus);
    }

    // The clock the frontend does not have: nobody edits the record, the
    // absence simply runs past the self-certification limit.
    [SkippableFact]
    public async Task AnOngoingAbsenceStartsAskingForAFitNoteOnItsOwn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness(start: "2026-06-29"));

        Assert.Equal(FitNoteStatus.SelfCertified, record.FitNoteStatus);

        _clock.Advance(TimeSpan.FromDays(10));

        Assert.Equal(
            FitNoteStatus.Awaiting, (await ReadAsync(provider, record.Id))!.FitNoteStatus);
    }

    [SkippableFact]
    public async Task AFitNoteOnTheRecordSettlesIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-01", end: "2026-06-20"));

        Assert.Equal(FitNoteStatus.Awaiting, record.FitNoteStatus);

        SicknessResult withNote = await Sickness(provider).AddDocumentAsync(
            record.Id,
            new SicknessDocumentRequest
            {
                Kind = SicknessDocumentKind.FitNote,
                Name = "fit-note-june.pdf",
                ValidFrom = new DateOnly(2026, 6, 1),
                ValidTo = new DateOnly(2026, 6, 20),
            });

        Assert.True(withNote.Succeeded, withNote.Outcome.ToString());
        Assert.Equal(FitNoteStatus.Received, withNote.Record!.FitNoteStatus);
        Assert.Single(withNote.Record.Documents);
    }

    [SkippableFact]
    public async Task AFitNoteThatRanOutIsExpired()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-01", end: "2026-06-20"));

        SicknessResult withNote = await Sickness(provider).AddDocumentAsync(
            record.Id,
            new SicknessDocumentRequest
            {
                Kind = SicknessDocumentKind.FitNote,
                Name = "fit-note-june.pdf",
                ValidTo = new DateOnly(2026, 6, 10),
            });

        Assert.Equal(FitNoteStatus.Expired, withNote.Record!.FitNoteStatus);
    }

    // ── exclusions ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnAbsenceIsExcludedFromScoringWithAReasonAndAName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-01", end: "2026-06-05"));

        SicknessResult excluded = await Sickness(provider).ExcludeAsync(
            record.Id,
            new ExclusionRequest
            {
                Category = ProtectedCategory.Disability,
                Reason = "Flare-up of a condition covered by a reasonable adjustment",
            });

        Assert.True(excluded.Succeeded, excluded.Outcome.ToString());
        Assert.Equal(ProtectedCategory.Disability, excluded.Record!.ExclusionCategory);

        BradfordDto score = await Sickness(provider).BradfordAsync(_bolaId, Viewer.Everything);

        Assert.Equal(0m, score.Score);
        Assert.Contains("adjustment", Assert.Single(score.Excluded).Reason, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task AnExclusionNeedsAReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());

        Assert.Equal(
            SicknessOutcome.ReasonRequired,
            (await Sickness(provider).ExcludeAsync(
                record.Id,
                new ExclusionRequest { Category = ProtectedCategory.Other, Reason = " " }))
                .Outcome);
    }

    [SkippableFact]
    public async Task AnExclusionIsLifted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-01", end: "2026-06-05"));

        await Sickness(provider).ExcludeAsync(
            record.Id,
            new ExclusionRequest { Category = ProtectedCategory.Other, Reason = "Entered in error" });

        SicknessResult cleared = await Sickness(provider).ClearExclusionAsync(record.Id);

        Assert.Null(cleared.Record!.ExclusionCategory);
        Assert.True((await Sickness(provider).BradfordAsync(_bolaId, Viewer.Everything)).Score > 0m);
    }

    // ── Bradford, from the database ─────────────────────────────────────────

    [SkippableFact]
    public async Task TheScoreComesOutOfTheRecordsAsTheFormulaSays()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Two spells of five working days each: S=2, D=10, B=40.
        await ReportedAsync(provider, Illness(start: "2026-03-02", end: "2026-03-06"));
        await ReportedAsync(provider, Illness(start: "2026-04-13", end: "2026-04-17"));

        BradfordDto score = await Sickness(provider).BradfordAsync(_bolaId, Viewer.Everything);

        Assert.Equal(2, score.Spells);
        Assert.Equal(10m, score.Days);
        Assert.Equal(40m, score.Score);
        Assert.Equal(BradfordAction.Monitor, score.Action);
        Assert.Equal("Bola Okafor", score.EmployeeName);
    }

    // The plumbing test: the engine is only right if it is handed the right
    // closure days. A holiday inside an absence is not a day off sick.
    [SkippableFact]
    public async Task PublicHolidaysComeOutOfTheScore()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SeedAsync(new PublicHoliday
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Date = new DateOnly(2026, 3, 4),
            Name = "Mid-week closure",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await ReportedAsync(provider, Illness(start: "2026-03-02", end: "2026-03-06"));

        Assert.Equal(4m, (await Sickness(provider).BradfordAsync(_bolaId, Viewer.Everything)).Days);
    }

    [SkippableFact]
    public async Task OneAnothersAbsencesDoNotMix()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-03-02", end: "2026-03-06"));
        await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-03-02", end: "2026-03-06"));

        Assert.Equal(1, (await Sickness(provider).BradfordAsync(_bolaId, Viewer.Everything)).Spells);
    }

    [SkippableFact]
    public async Task TheBoardRanksPeopleWorstFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Bola: four short spells — S=4, D=8, B=128.
        await ReportedAsync(provider, Illness(start: "2026-01-12", end: "2026-01-13"));
        await ReportedAsync(provider, Illness(start: "2026-02-09", end: "2026-02-10"));
        await ReportedAsync(provider, Illness(start: "2026-03-09", end: "2026-03-10"));
        await ReportedAsync(provider, Illness(start: "2026-04-13", end: "2026-04-14"));

        // Dele: one long spell — S=1, D=10, B=10.
        await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-03-02", end: "2026-03-13"));

        IReadOnlyList<BradfordRowDto> board =
            await Sickness(provider).BradfordBoardAsync(new BradfordBoardQuery(), Viewer.Everything);

        Assert.Equal(_bolaId, board[0].EmployeeId);
        Assert.Equal(128m, board[0].Score);
        Assert.Equal(BradfordAction.ManagerReview, board[0].Action);
        Assert.Equal(_deleId, board[1].EmployeeId);
    }

    [SkippableFact]
    public async Task TheBoardLeavesOutPeopleWithNothingToReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-03-02", end: "2026-03-06"));

        Assert.DoesNotContain(
            await Sickness(provider).BradfordBoardAsync(new BradfordBoardQuery(), Viewer.Everything),
            row => row.EmployeeId == _caraId);
    }

    [SkippableFact]
    public async Task TheBoardNarrowsToABandAndADepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-01-12", end: "2026-01-13"));
        await ReportedAsync(provider, Illness(start: "2026-02-09", end: "2026-02-10"));
        await ReportedAsync(provider, Illness(start: "2026-03-09", end: "2026-03-10"));
        await ReportedAsync(provider, Illness(start: "2026-04-13", end: "2026-04-14"));

        await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-03-02", end: "2026-03-13"));

        Assert.Equal(
            _bolaId,
            Assert.Single(await Sickness(provider).BradfordBoardAsync(
                new BradfordBoardQuery { AtLeast = BradfordAction.ManagerReview }, Viewer.Everything)).EmployeeId);

        Assert.Equal(
            _deleId,
            Assert.Single(await Sickness(provider).BradfordBoardAsync(
                new BradfordBoardQuery { DepartmentId = _salesId }, Viewer.Everything)).EmployeeId);
    }

    // ── the figures every screen shares ─────────────────────────────────────

    [SkippableFact]
    public async Task TheSummaryCountsEpisodesPeopleAndDaysLost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-01", end: "2026-06-05"));
        await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-06-08", end: "2026-06-09"));

        SicknessSummaryDto summary = await Sickness(provider).SummaryAsync(
            new SicknessSummaryQuery { From = new DateOnly(2026, 6, 1) }, Viewer.Everything);

        Assert.Equal(2, summary.Episodes);
        Assert.Equal(2, summary.People);
        Assert.Equal(7m, summary.DaysLost);
        Assert.Equal(3.5m, summary.AverageSpellDays);
        Assert.Equal(Today, summary.AsOf);
    }

    [SkippableFact]
    public async Task ARejectedAbsenceIsInNoFigures()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-01", end: "2026-06-05"));

        await Sickness(provider).RejectAsync(record.Id, "No contact, no evidence");

        SicknessSummaryDto summary = await Sickness(provider).SummaryAsync(
            new SicknessSummaryQuery { From = new DateOnly(2026, 6, 1) }, Viewer.Everything);

        Assert.Equal(0, summary.Episodes);
        Assert.Equal(0m, summary.DaysLost);
    }

    [SkippableFact]
    public async Task LongAndShortTermAbsenceAreCountedApart()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-04-01", end: "2026-05-20"));
        await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-06-08", end: "2026-06-09"));

        SicknessSummaryDto summary = await Sickness(provider).SummaryAsync(
            new SicknessSummaryQuery { From = new DateOnly(2026, 4, 1) }, Viewer.Everything);

        Assert.Equal(1, summary.LongTerm.Count);
        Assert.Equal(1, summary.ShortTerm.Count);
    }

    // ── what needs chasing ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnOutstandingFitNoteRaisesAnAlert()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-01"));

        SicknessAlertDto alert = Assert.Single(
            await Sickness(provider).AlertsAsync(Viewer.Everything),
            candidate => candidate.Kind == SicknessAlertKind.FitNoteOutstanding);

        Assert.Equal(_bolaId, alert.EmployeeId);

        // Still off and still unevidenced is the urgent one.
        Assert.True(alert.Urgent);
        Assert.Contains("Bola Okafor", alert.Message, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AReturnToWorkLeftUndoneRaisesAnAlert()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-01", end: "2026-06-03"));

        Assert.Contains(
            await Sickness(provider).AlertsAsync(Viewer.Everything),
            alert => alert.Kind == SicknessAlertKind.ReturnToWorkOverdue);
    }

    [SkippableFact]
    public async Task AReturnToWorkOnlyJustDueIsNotYetOverdue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-26", end: "2026-06-29"));

        Assert.DoesNotContain(
            await Sickness(provider).AlertsAsync(Viewer.Everything),
            alert => alert.Kind == SicknessAlertKind.ReturnToWorkOverdue);
    }

    // ── listing ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheListNarrowsToOnePersonsAbsences()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-01", end: "2026-06-05"));
        await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-06-08", end: "2026-06-09"));

        PagedResult<SicknessRecordDto> mine = await Sickness(provider).ListAsync(
            new SicknessQuery { EmployeeId = _bolaId }, Viewer.Everything, canViewMedical: true);

        Assert.Equal(_bolaId, Assert.Single(mine.Items).EmployeeId);
    }

    // An absence already under way belongs in this month's list, not only the
    // ones that began in it.
    [SkippableFact]
    public async Task TheListFindsAbsencesStraddlingTheWindow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-05-25", end: "2026-06-03"));

        PagedResult<SicknessRecordDto> june = await Sickness(provider).ListAsync(
            new SicknessQuery { From = new DateOnly(2026, 6, 1), To = new DateOnly(2026, 6, 30) }, Viewer.Everything);

        Assert.Single(june.Items);
    }

    [SkippableFact]
    public async Task TheListFindsWhatIsWaitingForAReturnToWork()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-01", end: "2026-06-03"));
        await ReportedAsync(provider, Illness(start: "2026-06-22"));

        PagedResult<SicknessRecordDto> due = await Sickness(provider).ListAsync(
            new SicknessQuery { ReturnToWorkPending = true }, Viewer.Everything);

        Assert.Equal(new DateOnly(2026, 6, 1), Assert.Single(due.Items).StartDate);
    }

    [SkippableFact]
    public async Task TheListFindsOutstandingFitNotes()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-01", end: "2026-06-20"));
        await ReportedAsync(provider, Illness(start: "2026-06-28", end: "2026-06-29"));

        PagedResult<SicknessRecordDto> chase = await Sickness(provider).ListAsync(
            new SicknessQuery { FitNoteOutstanding = true }, Viewer.Everything);

        Assert.Equal(new DateOnly(2026, 6, 1), Assert.Single(chase.Items).StartDate);
    }

    [SkippableFact]
    public async Task TheListSearchesByName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-06-01", end: "2026-06-05"));
        await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-06-08", end: "2026-06-09"));

        PagedResult<SicknessRecordDto> found = await Sickness(provider).ListAsync(
            new SicknessQuery { Search = "dele" }, Viewer.Everything);

        Assert.Equal(_deleId, Assert.Single(found.Items).EmployeeId);
    }

    [SkippableFact]
    public async Task TheNewestAbsenceIsListedFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportedAsync(provider, Illness(start: "2026-05-04", end: "2026-05-06"));
        await ReportedAsync(provider, Illness(start: "2026-06-01", end: "2026-06-03"));

        PagedResult<SicknessRecordDto> all = await Sickness(provider).ListAsync(new SicknessQuery(), Viewer.Everything);

        Assert.Equal(new DateOnly(2026, 6, 1), all.Items[0].StartDate);
    }

    // ── the configured approval chain ───────────────────────────────────────

    // HR could configure an approval chain for sickness absences and nothing read it:
    // the module's own approve and reject endpoints flipped the status directly, so a
    // company that set up a chain got a screen of settings with no effect.
    //
    // These two pin both halves of the fix — the chain drives the status when one
    // exists, and nothing changes for the companies that have none.
    [SkippableFact]
    public async Task AConfiguredChainDecidesAReportedAbsence()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerUserId = await SicknessChainAsync(provider);

        SicknessRecordDto reported = await ReportedAsync(
            provider, Illness(start: "2026-06-22", end: "2026-06-24"));

        Assert.Equal(SicknessApprovalStatus.AwaitingApproval, reported.ApprovalStatus);

        // The record now points at the chain rather than waiting for somebody to use
        // the module's own endpoint.
        await using (MoteeDbContext read = fixture.CreateContext(_tenantId))
        {
            SicknessRecord row = await read.SicknessRecords
                .FirstAsync(candidate => candidate.Id == reported.Id);

            Assert.NotNull(row.ApprovalInstanceId);
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            managerUserId.ToString();

        Guid approvalId;

        await using (MoteeDbContext read = fixture.CreateContext(_tenantId))
        {
            approvalId = (await read.SicknessRecords
                .FirstAsync(candidate => candidate.Id == reported.Id))
                .ApprovalInstanceId!.Value;
        }

        ApprovalResult decided = await Resolve<IApprovalService>(provider)
            .DecideAsync(approvalId, ApprovalStepStatus.Rejected, "Not accepted as sickness");

        Assert.True(decided.Succeeded, decided.Outcome.ToString());

        SicknessRecordDto? after = await ReadAsync(provider, reported.Id);

        Assert.Equal(SicknessApprovalStatus.Rejected, after!.ApprovalStatus);

        // Nobody owes a return-to-work for an absence that did not happen, and a chain
        // deciding it has to leave the record in the same shape the module's own path
        // would.
        Assert.Equal(RtwStatus.NotDue, after.ReturnToWork.Status);
    }

    // No chain configured: exactly as before, awaiting somebody's decision through the
    // module's own endpoints. The chain is an addition for companies that want one, not
    // a new requirement, and this is the test that stops it becoming one.
    [SkippableFact]
    public async Task WithNoChainAnAbsenceStillAwaitsTheModulesOwnDecision()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto reported = await ReportedAsync(
            provider, Illness(start: "2026-06-22", end: "2026-06-24"));

        Assert.Equal(SicknessApprovalStatus.AwaitingApproval, reported.ApprovalStatus);

        await using (MoteeDbContext read = fixture.CreateContext(_tenantId))
        {
            SicknessRecord row = await read.SicknessRecords
                .FirstAsync(candidate => candidate.Id == reported.Id);

            Assert.Null(row.ApprovalInstanceId);
        }

        Assert.True((await Sickness(provider).ApproveAsync(reported.Id)).Succeeded);

        Assert.Equal(
            SicknessApprovalStatus.Approved,
            (await ReadAsync(provider, reported.Id))!.ApprovalStatus);
    }

    // A sickness chain with a line manager who can actually act. Bola reports to Cara,
    // so a LineManager step lands on her. Returns her user id so a test can decide as
    // her.
    private async Task<Guid> SicknessChainAsync(ServiceProvider provider)
    {
        Guid managerUserId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            // The user is what links a decision to a person; the employee is what the
            // LineManager resolver lands on. Both, or the step resolves to somebody who
            // cannot sign in.
            seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
            {
                Id = managerUserId,
                FirstName = "Cara",
                LastName = "Approver",
                Email = "cara-approver@acme.com",
                NormalizedEmail = "CARA-APPROVER@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = managerUserId,
                TenantId = _tenantId,
                EmployeeId = _caraId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ApprovalTemplateResult created = await Resolve<IApprovalTemplateService>(provider)
            .CreateAsync(new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.SicknessAbsence,
                Name = "Sickness approval",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Manager review",
                        Approver = ApproverResolver.LineManager,
                        Required = true,
                    },
                ],
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return managerUserId;
    }

    // Signs the provider in as the account behind an employee, which is what
    // ICurrentEmployee resolves from: a user, a membership on this company, and the
    // employee id on that membership.
    private async Task SignInAsAsync(ServiceProvider provider, Guid employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
            {
                Id = userId,
                FirstName = "Signed",
                LastName = "In",
                Email = $"user-{userId:N}@acme.com",
                NormalizedEmail = $"USER-{userId:N}@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    private async Task SeedAsync<T>(T row) where T : class
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Add(row);

        await seed.SaveChangesAsync();
    }

    // ── saving an absence must not erase what they wrote ─────────────────────
    //
    // Found by the frontend reading the code. Their own words stopped coming back from
    // every read when the audited endpoint took over, so a screen that reads an absence,
    // changes a date and sends the rest back as it found it would send that field empty —
    // and the save would dutifully clear it. Nothing would notice: the field is not on the
    // response either, so the screen would show exactly what it showed before.

    [SkippableFact]
    public async Task AnUpdateThatSaysNothingAboutTheWrittenReasonKeepsIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());

        // The round-trip a screen makes: everything it was given back, and that field
        // absent because no read returns it.
        SicknessResult saved = await Sickness(provider).UpdateAsync(
            record.Id,
            Illness(end: "2026-07-01", detail: null));

        Assert.True(saved.Succeeded, saved.Outcome.ToString());

        // The date moved.
        Assert.Equal(new DateOnly(2026, 7, 1), saved.Record!.EndDate);

        // The words did not.
        Assert.True(saved.Record.HasReasonDetail);

        Assert.Equal(
            "Streaming cold, lost my voice",
            (await Sickness(provider).MedicalDetailAsync(record.Id, Viewer.Everything))!
                .ReasonDetail);
    }

    // Clearing it has to stay possible, or somebody who wrote something by mistake about
    // their own health cannot take it back.
    [SkippableFact]
    public async Task ButAnEmptyOneOnPurposeStillClearsIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness());

        SicknessResult saved = await Sickness(provider).UpdateAsync(
            record.Id,
            Illness(detail: ""));

        Assert.True(saved.Succeeded, saved.Outcome.ToString());
        Assert.False(saved.Record!.HasReasonDetail);

        Assert.Null(
            (await Sickness(provider).MedicalDetailAsync(record.Id, Viewer.Everything))!
                .ReasonDetail);
    }

    // And a new absence reported with nothing written still has nothing written — the
    // keep-what-is-there rule is about updates, where there is something to keep.
    [SkippableFact]
    public async Task AndReportingOneWithNothingWrittenIsUnchanged()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(provider, Illness(detail: null));

        Assert.False(record.HasReasonDetail);
    }

    // ── telling the company they are back ────────────────────────────────────
    //
    // The person who knows is the person who returned. Until now it needed Edit on the
    // whole register, so the absence sat reading as ongoing — which is what drives the
    // chasing, the fit-note reminders and the sick-pay figures.

    [SkippableFact]
    public async Task SomebodyCanRecordTheirOwnReturn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-08"));

        await SignInAsAsync(provider, _bolaId);

        SicknessResult back = await Sickness(provider).ReturnMineAsync(
            record.Id,
            new ReturnRequest
            {
                LastSickDay = new DateOnly(2026, 6, 10),
                ReturnDate = new DateOnly(2026, 6, 11),
            });

        Assert.True(back.Succeeded, back.Outcome.ToString());
        Assert.Equal(new DateOnly(2026, 6, 10), back.Record!.EndDate);
        Assert.Equal(AbsenceState.Returned, back.Record.AbsenceState);
    }

    // Closing the absence is all they may do. Recording their own return-to-work
    // interview as held is the one thing self-service must not allow, so there is no
    // mine/{id}/return-to-work at all — this pins that the opening route does not
    // complete it on the way past.
    [SkippableFact]
    public async Task AndTheReturnToWorkIsStillOwedAfterwards()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto record = await ReportedAsync(
            provider, Illness(start: "2026-06-01"));

        await SignInAsAsync(provider, _bolaId);

        SicknessResult back = await Sickness(provider).ReturnMineAsync(
            record.Id,
            new ReturnRequest
            {
                LastSickDay = new DateOnly(2026, 6, 12),
                ReturnDate = new DateOnly(2026, 6, 15),
            });

        Assert.True(back.Succeeded, back.Outcome.ToString());
        Assert.False(back.Record!.ReturnToWork.InterviewHeld);
        Assert.NotEqual(RtwStatus.Completed, back.Record.ReturnToWork.Status);
    }

    [SkippableFact]
    public async Task ButNotSomebodyElsesReturn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SicknessRecordDto theirs = await ReportedAsync(
            provider, Illness(employeeId: _deleId, start: "2026-06-08"));

        await SignInAsAsync(provider, _bolaId);

        SicknessResult back = await Sickness(provider).ReturnMineAsync(
            theirs.Id,
            new ReturnRequest { LastSickDay = new DateOnly(2026, 6, 10) });

        // Not found rather than refused: naming an absence somebody may not touch
        // already tells them it exists.
        Assert.Equal(SicknessOutcome.NotFound, back.Outcome);

        Assert.Null(
            (await Sickness(provider).GetAsync(theirs.Id, Viewer.Everything))!.EndDate);
    }
}
