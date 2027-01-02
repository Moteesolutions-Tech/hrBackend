using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Leave;
using Motee.Application.Organisation;
using Motee.Application.Settings;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Who else is off, whether the nominated cover is away, and whether saying yes would
// leave the department short.
//
// All three were worked out in the browser, from whatever requests the screen had
// already loaded, against a coverage ratio hardcoded in the client. So the answer
// depended on which page was open, no company could move the line, and nothing outside
// the browser could see them at all.
//
// The thing these tests are really pinning is that a warning is not a refusal. A
// department of three cannot keep three quarters of itself at work while anybody is off,
// and that is a fact about small teams rather than a reason to refuse their leave.
[Collection(PostgresCollection.Name)]
public class LeaveCoverageTests(PostgresFixture fixture)
{
    // Pinned and mid-year, for the reason the other leave suites are: these ranges sit a
    // few weeks out, and measured from the real clock they cross into the next leave year
    // once the calendar reaches December — where a monthly-accruing policy has nothing
    // accrued and the booking is refused for a balance reason that has nothing to do with
    // what is being tested.
    private static readonly DateOnly Pinned = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _annualTypeId;
    private Guid _engineeringId;
    private Guid _salesId;

    // The week everybody in here asks for, well clear of the notice the seeded annual
    // policy asks for, and a Monday so the range costs five days rather than three.
    private static DateOnly Week => Monday(Pinned.AddDays(30));

    private static DateOnly Monday(DateOnly from) =>
        from.AddDays(((int)DayOfWeek.Monday - (int)from.DayOfWeek + 7) % 7);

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

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual")
                .Select(type => type.Id)
                .FirstAsync();

            // The seeded UK calendar is real, so whether the test week contains a bank
            // holiday depends on when the suite runs — and a holiday inside the range
            // changes what it costs.
            seed.PublicHolidays.RemoveRange(seed.PublicHolidays);

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    // Somebody in a department, in post, so they count towards its headcount.
    private async Task<Guid> HireAsync(
        string first,
        Guid? departmentId = null,
        EmployeeStatus status = EmployeeStatus.Active,
        bool unassigned = false)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Employees.Add(new Employee
        {
            Id = id,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Status = status,
            StartDate = new DateOnly(2020, 1, 1),
            DepartmentId = unassigned ? null : departmentId ?? _engineeringId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    // Leave on the table rather than through the service: these tests are about what is
    // said over a set of bookings, and going through submission would bring the notice,
    // balance and overlap rules along with it — every one of which refuses something
    // these cases need to exist.
    private async Task<Guid> BookedAsync(
        Guid employeeId,
        DateOnly start,
        DateOnly end,
        LeaveRequestStatus status = LeaveRequestStatus.Approved)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.LeaveRequests.Add(new LeaveRequest
        {
            Id = id,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            LeaveTypeId = _annualTypeId,
            StartDate = start,
            EndDate = end,
            TotalDays = end.DayNumber - start.DayNumber + 1,
            LeaveYearStart = new DateOnly(Pinned.Year, 1, 1),
            Status = status,
            SubmittedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    private Task<LeaveQuoteDto> QuoteAsync(
        ServiceProvider provider,
        Guid employeeId,
        Guid? reliefId = null,
        Guid? excludeRequestId = null,
        Viewer? viewer = null) =>
        Resolve<ILeaveRequestService>(provider).QuoteAsync(
            new LeaveQuoteRequest
            {
                EmployeeId = employeeId,
                LeaveTypeId = _annualTypeId,
                StartDate = Week,
                EndDate = Week.AddDays(4),
                ReliefEmployeeId = reliefId,
                ExcludeRequestId = excludeRequestId,
            },
            viewer ?? Viewer.Everything);

    private static LeaveWarningDto? Warning(LeaveQuoteDto quote, LeaveWarningKind kind) =>
        quote.Warnings.FirstOrDefault(warning => warning.Kind == kind);

    // ── colleagues ─────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AColleagueOffTheSameWeekIsWarnedAboutRatherThanRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(colleague, Week, Week.AddDays(4));

        LeaveQuoteDto quote = await QuoteAsync(provider, asking);

        // The point of the whole feature: it is said, and the request still stands.
        Assert.Empty(quote.Problems);

        LeaveWarningDto? warning = Warning(quote, LeaveWarningKind.ColleaguesAway);

        Assert.NotNull(warning);
        Assert.Equal(colleague, Assert.Single(warning.Who).EmployeeId);
        Assert.Contains("Chidi", warning.Message, StringComparison.Ordinal);
        Assert.Contains("Engineering", warning.Message, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task SomebodyInAnotherDepartmentIsNotACollision()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid elsewhere = await HireAsync("Chidi", _salesId);

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(elsewhere, Week, Week.AddDays(4));

        LeaveQuoteDto quote = await QuoteAsync(provider, asking);

        Assert.DoesNotContain(
            quote.Warnings, warning => warning.Kind == LeaveWarningKind.ColleaguesAway);
    }

    [SkippableFact]
    public async Task ARequestSomebodyHasAlreadyTurnedDownIsNotACollision()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(colleague, Week, Week.AddDays(4), LeaveRequestStatus.Rejected);

        LeaveQuoteDto quote = await QuoteAsync(provider, asking);

        Assert.DoesNotContain(
            quote.Warnings, warning => warning.Kind == LeaveWarningKind.ColleaguesAway);
    }

    // A request that is still waiting counts. It is not an absence yet, but approving
    // this one without seeing it is exactly how two people end up off the same week.
    [SkippableFact]
    public async Task ARequestNobodyHasDecidedYetStillCounts()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(colleague, Week, Week.AddDays(4), LeaveRequestStatus.Pending);

        Assert.NotNull(Warning(
            await QuoteAsync(provider, asking), LeaveWarningKind.ColleaguesAway));
    }

    // Touching at one end is an overlap. Somebody back on the Friday this request starts
    // is off on the Friday this request starts.
    [SkippableFact]
    public async Task LeaveThatOnlyOverlapsByADayStillCounts()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(colleague, Week.AddDays(-5), Week);

        Assert.NotNull(Warning(
            await QuoteAsync(provider, asking), LeaveWarningKind.ColleaguesAway));
    }

    [SkippableFact]
    public async Task LeaveThatEndsTheDayBeforeDoesNot()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(colleague, Week.AddDays(-5), Week.AddDays(-1));

        Assert.DoesNotContain(
            (await QuoteAsync(provider, asking)).Warnings,
            warning => warning.Kind == LeaveWarningKind.ColleaguesAway);
    }

    // Four and a count, rather than a sentence fifty names long. The rest are in Who, so
    // a screen that wants all of them never has to read them back out of the text.
    [SkippableFact]
    public async Task ALongListIsSummarisedInTheSentenceAndCompleteInTheField()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");

        foreach (string name in new string[] { "Chidi", "Dele", "Emeka", "Femi", "Gbenga" })
        {
            await BookedAsync(await HireAsync(name), Week, Week.AddDays(4));
        }

        LeaveWarningDto warning = Warning(
            await QuoteAsync(provider, asking), LeaveWarningKind.ColleaguesAway)!;

        Assert.Equal(5, warning.Who.Count);
        Assert.Contains("5 other members", warning.Message, StringComparison.Ordinal);
        Assert.Contains("and 2 more", warning.Message, StringComparison.Ordinal);
    }

    // ── the nominated cover ────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheNominatedCoverBeingAwayIsItsOwnWarning()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid cover = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(cover, Week.AddDays(2), Week.AddDays(6));

        LeaveWarningDto? warning = Warning(
            await QuoteAsync(provider, asking, reliefId: cover),
            LeaveWarningKind.CoverAlsoAway);

        Assert.NotNull(warning);
        Assert.Contains("Chidi", warning.Message, StringComparison.Ordinal);
        Assert.Contains("cover", warning.Message, StringComparison.Ordinal);
        Assert.Equal(cover, Assert.Single(warning.Who).EmployeeId);
    }

    // Deliberately not department-scoped, and the one rule here that is asymmetric with
    // the colleagues check: cover is routinely nominated from another team, and that is
    // the case most worth catching, because nobody reviewing Engineering's leave would
    // think to look at Sales.
    [SkippableFact]
    public async Task CoverNominatedFromAnotherTeamStillCounts()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid cover = await HireAsync("Chidi", _salesId);

        await BookedAsync(cover, Week, Week.AddDays(4));

        Assert.NotNull(Warning(
            await QuoteAsync(provider, asking, reliefId: cover),
            LeaveWarningKind.CoverAlsoAway));
    }

    [SkippableFact]
    public async Task CoverWhoIsAtWorkIsNotWarnedAbout()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid cover = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        Assert.DoesNotContain(
            (await QuoteAsync(provider, asking, reliefId: cover)).Warnings,
            warning => warning.Kind == LeaveWarningKind.CoverAlsoAway);
    }

    // ── how many would be left ─────────────────────────────────────────────

    [SkippableFact]
    public async Task ApprovingBelowTheShareThatHasToStayAtWorkIsWarnedAbout()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Four in the team. Three quarters of four is three, and approving this leaves
        // two once one colleague is already off.
        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(colleague, Week, Week.AddDays(4));

        LeaveWarningDto? warning = Warning(
            await QuoteAsync(provider, asking), LeaveWarningKind.ShortStaffed);

        Assert.NotNull(warning);
        Assert.Equal(4, warning.TeamSize);
        Assert.Equal(2, warning.AtWorkIfApproved);
        Assert.Equal(3, warning.MinimumAtWork);
        Assert.Contains("2 of 4", warning.Message, StringComparison.Ordinal);
    }

    // One person off out of eight leaves seven, and six is the floor. Nothing to say.
    [SkippableFact]
    public async Task ABigEnoughTeamCanSpareSomebody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");

        foreach (string name in
            new string[] { "Chidi", "Dele", "Emeka", "Femi", "Gbenga", "Hauwa" })
        {
            await HireAsync(name);
        }

        Assert.DoesNotContain(
            (await QuoteAsync(provider, asking)).Warnings,
            warning => warning.Kind == LeaveWarningKind.ShortStaffed);
    }

    // Who the company has, not who the screen had loaded — and not the leavers either.
    // Counting somebody who has left inflates the headcount, which raises the floor and
    // warns about a department that is perfectly well covered.
    [SkippableFact]
    public async Task TheHeadcountIsWhoIsActuallyInPost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");

        await HireAsync("Chidi");
        await HireAsync("Dele");

        // In the department and not at work: neither has started, and one has gone.
        await HireAsync("Emeka", status: EmployeeStatus.Pending);
        await HireAsync("Femi", status: EmployeeStatus.Inactive);

        LeaveWarningDto? warning = Warning(
            await QuoteAsync(provider, asking), LeaveWarningKind.ShortStaffed);

        Assert.NotNull(warning);
        Assert.Equal(3, warning.TeamSize);
    }

    // More people off than the department has is possible — somebody off long-term sick
    // is still on the headcount — and "would leave only -1 of 3" reads as a bug.
    [SkippableFact]
    public async Task TheFigureIsNeverNegative()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");

        await BookedAsync(await HireAsync("Chidi"), Week, Week.AddDays(4));
        await BookedAsync(await HireAsync("Dele"), Week, Week.AddDays(4));
        await BookedAsync(await HireAsync("Emeka"), Week, Week.AddDays(4));

        LeaveWarningDto? warning = Warning(
            await QuoteAsync(provider, asking), LeaveWarningKind.ShortStaffed);

        Assert.NotNull(warning);
        Assert.Equal(0, warning.AtWorkIfApproved);
    }

    // A company with no departments yet is not short-staffed, it is unmeasured — and
    // "the whole company is already off" on every request would be noise.
    [SkippableFact]
    public async Task SomebodyWithNoDepartmentIsNotMeasured()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben", unassigned: true);

        await BookedAsync(await HireAsync("Chidi"), Week, Week.AddDays(4));

        Assert.Empty((await QuoteAsync(provider, asking)).Warnings);
    }

    // ── the line the company draws ─────────────────────────────────────────

    [SkippableFact]
    public async Task TheRatioStartsAtTheFigureTheBrowserHadHardcoded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        LeaveCoverSettings cover = await Resolve<ISettingsService>(provider).LeaveCoverAsync();

        Assert.Equal(0.75m, cover.MinimumAtWorkRatio);
        Assert.Equal(0.75m, cover.DefaultRatio);
    }

    [SkippableFact]
    public async Task ACompanyCanMoveTheLine()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(colleague, Week, Week.AddDays(4));

        // Warned at three quarters, where the floor is three of four.
        Assert.NotNull(Warning(
            await QuoteAsync(provider, asking), LeaveWarningKind.ShortStaffed));

        SettingsResult<LeaveCoverSettings> saved = await Resolve<ISettingsService>(provider)
            .SaveLeaveCoverAsync(new LeaveCoverRequest { MinimumAtWorkRatio = 0.5m });

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        // Half of four is two, and two would still be in. Nothing to say now.
        Assert.DoesNotContain(
            (await QuoteAsync(provider, asking)).Warnings,
            warning => warning.Kind == LeaveWarningKind.ShortStaffed);
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(-0.5)]
    [InlineData(1.5)]
    public async Task ARatioThatCannotMeanAnythingIsRefused(double ratio)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        SettingsResult<LeaveCoverSettings> saved = await Resolve<ISettingsService>(provider)
            .SaveLeaveCoverAsync(new LeaveCoverRequest
            {
                MinimumAtWorkRatio = (decimal)ratio,
            });

        Assert.False(saved.Succeeded);
        Assert.Equal(SettingsRefusal.CoverRatioOutOfRange, saved.Refusal);
    }

    // A ratio of 1 is a company saying nobody may be off while anybody else is. Odd, and
    // theirs to say — a shift-covered site really does work that way.
    [SkippableFact]
    public async Task EverybodyAtWorkIsAValidThingToAskFor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Resolve<ISettingsService>(provider)
            .SaveLeaveCoverAsync(new LeaveCoverRequest { MinimumAtWorkRatio = 1m }))
            .Succeeded);
    }

    // ── the register, not only the quote ───────────────────────────────────

    // The review screen opens its modal from the row it already has rather than fetching
    // the request again, so a warning that only arrived on the single read would never be
    // shown to the person deciding.
    [SkippableFact]
    public async Task EveryRowOfTheRegisterCarriesItsOwnWarnings()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        Guid waiting = await BookedAsync(
            asking, Week, Week.AddDays(4), LeaveRequestStatus.Pending);

        await BookedAsync(colleague, Week, Week.AddDays(4));

        PagedResult<LeaveRequestDto> page = await Resolve<ILeaveRequestService>(provider)
            .ListAsync(new LeaveRequestQuery(), Viewer.Everything);

        LeaveRequestDto row = Assert.Single(page.Items, item => item.Id == waiting);

        Assert.Contains(row.Warnings, warning => warning.Kind == LeaveWarningKind.ColleaguesAway);
        Assert.Contains(row.Warnings, warning => warning.Kind == LeaveWarningKind.ShortStaffed);
    }

    // A warning informs a decision, and "approving this would leave only 2 of 4" is not
    // true of something that was approved last month.
    [SkippableFact]
    public async Task ARequestSomebodyHasAlreadyDecidedCarriesNone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        Guid decided = await BookedAsync(asking, Week, Week.AddDays(4));

        await BookedAsync(colleague, Week, Week.AddDays(4));

        LeaveRequestDto? row = await Resolve<ILeaveRequestService>(provider)
            .GetAsync(decided, Viewer.Everything);

        Assert.NotNull(row);
        Assert.Empty(row.Warnings);
    }

    // A pending request occupies its own dates, so without the exclusion an amendment
    // that keeps the same week reports its own author as a colleague already off.
    [SkippableFact]
    public async Task AnAmendmentIsNotACollisionWithItself()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");

        await HireAsync("Chidi");
        await HireAsync("Dele");
        await HireAsync("Emeka");

        Guid mine = await BookedAsync(
            asking, Week, Week.AddDays(4), LeaveRequestStatus.Pending);

        Assert.Empty(
            (await QuoteAsync(provider, asking, excludeRequestId: mine)).Warnings);
    }

    // ── who may read a name ────────────────────────────────────────────────

    // The count is the truth about the department whoever asks — an employee told their
    // team is fine when it is not has been lied to — but a name is a different question.
    // Somebody booking their own leave learns that two colleagues are off without
    // learning which two.
    [SkippableFact]
    public async Task AnEmployeeIsToldHowManyAreOffWithoutBeingToldWho()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid colleague = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(colleague, Week, Week.AddDays(4));

        LeaveWarningDto? warning = Warning(
            await QuoteAsync(provider, asking, viewer: Viewer.Themselves(asking)),
            LeaveWarningKind.ColleaguesAway);

        Assert.NotNull(warning);
        Assert.Contains("1 other member", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Chidi", warning.Message, StringComparison.Ordinal);
        Assert.Empty(warning.Who);

        // And the figures are unchanged, because they are about the department rather
        // than about who is asking.
        LeaveWarningDto? coverage = Warning(
            await QuoteAsync(provider, asking, viewer: Viewer.Themselves(asking)),
            LeaveWarningKind.ShortStaffed);

        Assert.NotNull(coverage);
        Assert.Equal(4, coverage.TeamSize);
        Assert.Equal(2, coverage.AtWorkIfApproved);
    }

    // The exception, and the reason it is one: the requester chose this person as their
    // cover, so the name is already on the form in front of them. Withholding it leaves
    // "somebody is assigned as cover but is away", which helps nobody.
    [SkippableFact]
    public async Task ButTheCoverTheyNominatedThemselvesIsStillNamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid cover = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(cover, Week, Week.AddDays(4));

        LeaveWarningDto? warning = Warning(
            await QuoteAsync(
                provider, asking, reliefId: cover, viewer: Viewer.Themselves(asking)),
            LeaveWarningKind.CoverAlsoAway);

        Assert.NotNull(warning);
        Assert.Contains("Chidi", warning.Message, StringComparison.Ordinal);
    }

    // ── a refusal does not hide the warnings ───────────────────────────────

    // Somebody whose dates are refused still wants to know their cover is away before
    // they go and rework them. A form that reveals one problem at a time gets abandoned.
    [SkippableFact]
    public async Task AQuoteThatRefusesStillSaysWhoIsAway()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid asking = await HireAsync("Ben");
        Guid cover = await HireAsync("Chidi");

        await HireAsync("Dele");
        await HireAsync("Emeka");

        await BookedAsync(cover, Week, Week.AddDays(4));

        // Their own leave over the same week, which the overlap rule refuses.
        await BookedAsync(asking, Week, Week.AddDays(4));

        LeaveQuoteDto quote = await QuoteAsync(provider, asking, reliefId: cover);

        Assert.Contains(LeaveRequestOutcome.Overlaps, quote.Problems);
        Assert.NotNull(Warning(quote, LeaveWarningKind.CoverAlsoAway));
    }
}
