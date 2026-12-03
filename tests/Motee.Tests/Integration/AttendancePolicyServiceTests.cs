using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Attendance;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Domain.Attendance;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The deduction policy and the presence checks.
//
// Both tabs were blurred in the frontend for want of an endpoint, and the deduction
// policy lived in a browser store that survived nothing.
//
// Three rules here only show up against a database. A prompt past its window is closed
// on read, because nothing else goes back and does it. A late answer is refused rather
// than quietly accepted. And the presence log is narrowed to the viewer, because it is
// a record of who was at their desk.
[Collection(PostgresCollection.Name)]
public class AttendancePolicyServiceTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _engineeringId;
    private Guid _salesId;
    private Guid _adaId;
    private Guid _salesPersonId;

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

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _adaId = Add(seed, "Ada", _engineeringId);
            _salesPersonId = Add(seed, "Chidi", _salesId);

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private Guid Add(MoteeDbContext seed, string first, Guid departmentId)
    {
        Guid id = Guid.NewGuid();

        seed.Employees.Add(new Employee
        {
            Id = id,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            DepartmentId = departmentId,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 4),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        return id;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IAttendancePolicyService Policies(ServiceProvider provider) =>
        Resolve<IAttendancePolicyService>(provider);

    // ── the deduction policy ────────────────────────────────────────────────

    // Defaults rather than nothing for a company that has never opened the screen. An
    // empty response would render the form blank instead of showing what applies.
    [SkippableFact]
    public async Task APolicyNobodyHasSetComesBackAsDefaults()
    {
        ServiceProvider provider = await ArrangeAsync();

        DeductionPolicyDto policy = await Policies(provider).DeductionPolicyAsync();

        Assert.False(policy.Saved);
        Assert.Equal(10, policy.GraceMinutes);
        Assert.False(policy.Late.Enabled);
    }

    [SkippableFact]
    public async Task APolicyIsSavedAndReadBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        AttendancePolicyResult<DeductionPolicyDto> saved = await Policies(provider)
            .SaveDeductionPolicyAsync(new DeductionPolicyRequest
            {
                GraceMinutes = 15,
                Currency = "ngn",
                Late = new DeductionRuleDto
                {
                    Enabled = true, Basis = DeductionBasis.Flat, Amount = 2000m,
                },
                Absence = new DeductionRuleDto
                {
                    Enabled = true,
                    Basis = DeductionBasis.PercentOfDailyRate,
                    Amount = 100m,
                },
            });

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        DeductionPolicyDto policy = await Policies(provider).DeductionPolicyAsync();

        Assert.True(policy.Saved);
        Assert.Equal(15, policy.GraceMinutes);

        // Normalised, so a client sending "ngn" and one sending "NGN" do not read as
        // two currencies.
        Assert.Equal("NGN", policy.Currency);
        Assert.Equal(2000m, policy.Late.Amount);
        Assert.Equal(DeductionBasis.PercentOfDailyRate, policy.Absence.Basis);

        // A rule nobody sent stays off rather than becoming an enabled zero.
        Assert.False(policy.EarlyDeparture.Enabled);
    }

    // Saved twice is one row: "what does being late cost" cannot have two answers.
    [SkippableFact]
    public async Task SavingThePolicyTwiceKeepsOneRow()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Policies(provider).SaveDeductionPolicyAsync(
            new DeductionPolicyRequest { GraceMinutes = 5 });

        await Policies(provider).SaveDeductionPolicyAsync(
            new DeductionPolicyRequest { GraceMinutes = 20 });

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(1, await read.AttendanceDeductionPolicies.CountAsync());
        Assert.Equal(20, (await Policies(provider).DeductionPolicyAsync()).GraceMinutes);
    }

    [SkippableFact]
    public async Task NegativeGraceIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        AttendancePolicyResult<DeductionPolicyDto> saved = await Policies(provider)
            .SaveDeductionPolicyAsync(new DeductionPolicyRequest { GraceMinutes = -1 });

        Assert.Equal(AttendancePolicyRefusal.GraceNegative, saved.Refusal);
    }

    [SkippableFact]
    public async Task APercentageOverAHundredIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        AttendancePolicyResult<DeductionPolicyDto> saved = await Policies(provider)
            .SaveDeductionPolicyAsync(new DeductionPolicyRequest
            {
                Late = new DeductionRuleDto
                {
                    Enabled = true,
                    Basis = DeductionBasis.PercentOfDailyRate,
                    Amount = 150m,
                },
            });

        Assert.Equal(AttendancePolicyRefusal.AmountOutOfRange, saved.Refusal);
    }

    // ── presence settings ───────────────────────────────────────────────────

    [SkippableFact]
    public async Task PresenceChecksAreOffUntilSomebodyTurnsThemOn()
    {
        ServiceProvider provider = await ArrangeAsync();

        PresenceSettingsDto settings = await Policies(provider).PresenceSettingsAsync();

        Assert.False(settings.Saved);
        Assert.False(settings.Enabled);
        Assert.Equal(2, settings.MissThreshold);
    }

    [SkippableFact]
    public async Task PresenceSettingsAreSavedAndReadBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        AttendancePolicyResult<PresenceSettingsDto> saved = await Policies(provider)
            .SavePresenceSettingsAsync(new PresenceSettingsRequest
            {
                Enabled = true,
                IntervalMinMinutes = 20,
                IntervalMaxMinutes = 45,
                ResponseWindowSeconds = 90,
                MissThreshold = 3,
                PauseDuringBreaks = false,
            });

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        PresenceSettingsDto settings = await Policies(provider).PresenceSettingsAsync();

        Assert.True(settings.Saved);
        Assert.True(settings.Enabled);
        Assert.Equal(20, settings.IntervalMinMinutes);
        Assert.Equal(3, settings.MissThreshold);
        Assert.False(settings.PauseDuringBreaks);
    }

    [SkippableFact]
    public async Task AnInvertedIntervalIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        AttendancePolicyResult<PresenceSettingsDto> saved = await Policies(provider)
            .SavePresenceSettingsAsync(new PresenceSettingsRequest
            {
                IntervalMinMinutes = 40,
                IntervalMaxMinutes = 20,
            });

        Assert.Equal(AttendancePolicyRefusal.IntervalInverted, saved.Refusal);
    }

    [SkippableFact]
    public async Task AThresholdOfNothingIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        AttendancePolicyResult<PresenceSettingsDto> saved = await Policies(provider)
            .SavePresenceSettingsAsync(new PresenceSettingsRequest { MissThreshold = 0 });

        Assert.Equal(AttendancePolicyRefusal.ThresholdTooLow, saved.Refusal);
    }

    // A refused save leaves nothing behind. Half-written settings would be worse than
    // none, because the screen would show them as configured.
    [SkippableFact]
    public async Task ARefusedSaveWritesNothing()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Policies(provider).SavePresenceSettingsAsync(
            new PresenceSettingsRequest { MissThreshold = 0 });

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await read.PresenceCheckSettings.CountAsync());
    }

    // ── prompts ─────────────────────────────────────────────────────────────

    private async Task<Guid> PromptAsync(
        Guid employeeId,
        string triggeredAt,
        int window = 60,
        PresencePromptOutcome outcome = PresencePromptOutcome.Pending)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.PresencePrompts.Add(new PresencePrompt
        {
            Id = id,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            SessionDate = Today,
            TriggeredAt = DateTimeOffset.Parse(triggeredAt, null),
            ResponseWindowSeconds = window,
            Outcome = outcome,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    [SkippableFact]
    public async Task APendingPromptIsOfferedToItsEmployee()
    {
        ServiceProvider provider = await ArrangeAsync();

        // Thirty seconds ago, with a sixty-second window: still answerable.
        await PromptAsync(_adaId, "2026-06-30T08:59:30Z");

        PresencePromptDto prompt = Assert.Single(
            await Policies(provider).MyPromptsAsync(_adaId));

        Assert.Equal(PresencePromptOutcome.Pending, prompt.Outcome);

        // The deadline comes from the server, so a countdown cannot disagree about when
        // the prompt closed.
        Assert.Equal(
            DateTimeOffset.Parse("2026-06-30T09:00:30Z", null), prompt.ExpiresAt);
    }

    // Closed on read, because nothing else will go back and do it. A prompt left
    // pending for ever keeps its stretch out of both the active and inactive columns.
    [SkippableFact]
    public async Task APromptPastItsWindowIsMarkedMissedWhenRead()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid promptId = await PromptAsync(_adaId, "2026-06-30T08:30:00Z");

        Assert.Empty(await Policies(provider).MyPromptsAsync(_adaId));

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            PresencePromptOutcome.Missed,
            (await read.PresencePrompts.FirstAsync(row => row.Id == promptId)).Outcome);
    }

    [SkippableFact]
    public async Task AnsweringInTimeConfirmsIt()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid promptId = await PromptAsync(_adaId, "2026-06-30T08:59:30Z");

        AttendancePolicyResult<PresencePromptDto> answered =
            await Policies(provider).RespondAsync(_adaId, promptId);

        Assert.True(answered.Succeeded, answered.Outcome.ToString());
        Assert.Equal(PresencePromptOutcome.Confirmed, answered.Value!.Outcome);
        Assert.NotNull(answered.Value.RespondedAt);
    }

    // A late answer is refused rather than quietly accepted, and the prompt is recorded
    // as missed — so the screen says it expired instead of appearing to take it.
    [SkippableFact]
    public async Task AnsweringTooLateIsRefusedAndRecordedAsMissed()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid promptId = await PromptAsync(_adaId, "2026-06-30T08:30:00Z");

        AttendancePolicyResult<PresencePromptDto> answered =
            await Policies(provider).RespondAsync(_adaId, promptId);

        Assert.Equal(AttendancePolicyOutcome.AlreadyClosed, answered.Outcome);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            PresencePromptOutcome.Missed,
            (await read.PresencePrompts.FirstAsync(row => row.Id == promptId)).Outcome);
    }

    // Nobody answers for anybody else: the answer is the evidence.
    [SkippableFact]
    public async Task AnsweringSomebodyElsesPromptIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid promptId = await PromptAsync(_salesPersonId, "2026-06-30T08:59:30Z");

        AttendancePolicyResult<PresencePromptDto> answered =
            await Policies(provider).RespondAsync(_adaId, promptId);

        Assert.Equal(AttendancePolicyOutcome.NotYours, answered.Outcome);
    }

    [SkippableFact]
    public async Task AnsweringTwiceIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid promptId = await PromptAsync(_adaId, "2026-06-30T08:59:30Z");

        Assert.True((await Policies(provider).RespondAsync(_adaId, promptId)).Succeeded);

        Assert.Equal(
            AttendancePolicyOutcome.AlreadyClosed,
            (await Policies(provider).RespondAsync(_adaId, promptId)).Outcome);
    }

    // ── the log ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheLogCountsEachOutcomeSeparately()
    {
        ServiceProvider provider = await ArrangeAsync();

        await PromptAsync(
            _adaId, "2026-06-30T08:00:00Z", outcome: PresencePromptOutcome.Confirmed);
        await PromptAsync(
            _adaId, "2026-06-30T08:20:00Z", outcome: PresencePromptOutcome.Missed);
        await PromptAsync(_adaId, "2026-06-30T08:59:30Z");

        PresenceDayDto day = Assert.Single(
            await Policies(provider).LogAsync(Viewer.Everything, Today));

        Assert.Equal(3, day.TotalPrompts);
        Assert.Equal(1, day.Confirmed);
        Assert.Equal(1, day.Missed);

        // Pending is its own column rather than folded into either of the others.
        Assert.Equal(1, day.Pending);
    }

    // The run has to be consecutive. Two misses either side of a confirmation is not a
    // stretch away from the desk, and reading it as one would log somebody inactive for
    // answering in the middle.
    [SkippableFact]
    public async Task OnlyConsecutiveMissesCountAsARun()
    {
        ServiceProvider provider = await ArrangeAsync();

        await PromptAsync(
            _adaId, "2026-06-30T08:00:00Z", outcome: PresencePromptOutcome.Missed);
        await PromptAsync(
            _adaId, "2026-06-30T08:20:00Z", outcome: PresencePromptOutcome.Confirmed);
        await PromptAsync(
            _adaId, "2026-06-30T08:40:00Z", outcome: PresencePromptOutcome.Missed);

        PresenceDayDto day = Assert.Single(
            await Policies(provider).LogAsync(Viewer.Everything, Today));

        Assert.Equal(2, day.Missed);
        Assert.Equal(1, day.LongestMissedRun);
        Assert.False(day.LoggedInactive);
    }

    [SkippableFact]
    public async Task AConsecutiveRunReachingTheThresholdIsLoggedInactive()
    {
        ServiceProvider provider = await ArrangeAsync();

        await PromptAsync(
            _adaId, "2026-06-30T08:00:00Z", outcome: PresencePromptOutcome.Missed);
        await PromptAsync(
            _adaId, "2026-06-30T08:20:00Z", outcome: PresencePromptOutcome.Missed);

        PresenceDayDto day = Assert.Single(
            await Policies(provider).LogAsync(Viewer.Everything, Today));

        Assert.Equal(2, day.LongestMissedRun);
        Assert.True(day.LoggedInactive);
    }

    // A presence log is a record of who was at their desk, so a viewer who cannot read
    // somebody does not get their day.
    [SkippableFact]
    public async Task TheLogIsNarrowedToTheViewersReach()
    {
        ServiceProvider provider = await ArrangeAsync();

        await PromptAsync(
            _adaId, "2026-06-30T08:00:00Z", outcome: PresencePromptOutcome.Confirmed);
        await PromptAsync(
            _salesPersonId, "2026-06-30T08:00:00Z", outcome: PresencePromptOutcome.Confirmed);

        Assert.Equal(2, (await Policies(provider).LogAsync(Viewer.Everything, Today)).Count);

        PresenceDayDto sales = Assert.Single(await Policies(provider).LogAsync(
            Viewer.Of(DataScope.Departments([_salesId]), _salesPersonId), Today));

        Assert.Equal(_salesPersonId, sales.EmployeeId);
    }

    [SkippableFact]
    public async Task TheLogIsEmptyForADayWithNoPrompts()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Empty(
            await Policies(provider).LogAsync(Viewer.Everything, new DateOnly(2026, 1, 1)));
    }
}
