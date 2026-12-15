using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Motee.Api.Jobs;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Attendance;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The sweep that asks people who are clocked in whether they are still there.
//
// The half of presence checking nobody built. Settings, the employee's prompt
// screen, the answer endpoint and the HR presence log all shipped; no code
// outside a test had ever written a PresencePrompt. A company could switch
// presence checking on, be shown no error, and never be prompted — and the
// feature's own tests passed throughout, because each seeded the prompts it
// needed straight into the table.
//
// Written before the job.
[Collection(PostgresCollection.Name)]
public class PresenceCheckJobTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _employeeId;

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

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _employeeId = (await Resolve<IEmployeeService>(provider).CreateAsync(
            new EmployeeRequest
            {
                FirstName = "Bola",
                LastName = "Okafor",
                Email = "bola@acme.com",
                Phone = "08012345678",
                JobTitle = "Engineer",
                DepartmentId = departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = EmployeeStatus.Active,
            })).Employee!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    // Built by hand rather than resolved, like the expiry sweep's: the job is
    // registered by the Hangfire setup, which is not part of the graph these tests
    // build.
    private static PresenceCheckJob JobIn(IServiceScope scope) =>
        new(
            scope.ServiceProvider.GetRequiredService<MoteeDbContext>(),
            scope.ServiceProvider.GetRequiredService<TimeProvider>(),
            scope.ServiceProvider
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger<PresenceCheckJob>());

    // Run as a worker would: with no tenant of its own, so AmbientTenant is what
    // resolves. Leaving an explicit tenant set would have every sweep read the
    // first tenant's rows and pass by coincidence.
    private static async Task SweepAsync(ServiceProvider provider)
    {
        PostgresFixture.MutableTenant current =
            provider.GetRequiredService<PostgresFixture.MutableTenant>();

        Guid? acting = current.TenantId;
        current.TenantId = null;

        try
        {
            using IServiceScope scope = provider.CreateScope();

            await JobIn(scope).RunAsync();
        }
        finally
        {
            current.TenantId = acting;
        }
    }

    private async Task SettingsAsync(
        bool enabled = true,
        int min = 15,
        int max = 30,
        int windowSeconds = 60,
        bool pauseDuringBreaks = true)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        context.PresenceCheckSettings.Add(new PresenceCheckSettings
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Enabled = enabled,
            IntervalMinMinutes = min,
            IntervalMaxMinutes = max,
            ResponseWindowSeconds = windowSeconds,
            MissThreshold = 2,
            PauseDuringBreaks = pauseDuringBreaks,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await context.SaveChangesAsync();
    }

    /// <summary>A clocked-in day that started <paramref name="minutesAgo"/> ago.</summary>
    private async Task<Guid> ClockedInAsync(
        int minutesAgo,
        bool onBreak = false,
        bool clockedOut = false)
    {
        DateTimeOffset start = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        AttendanceRecord record = new()
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = _employeeId,
            Date = DateOnly.FromDateTime(start.UtcDateTime),
            ClockInAt = start,
            ClockOutAt = clockedOut ? DateTimeOffset.UtcNow.AddMinutes(-1) : null,
            Breaks = onBreak
                ? [new BreakInterval { Start = DateTimeOffset.UtcNow.AddMinutes(-5) }]
                : [],
            CreatedAt = start,
            UpdatedAt = start,
        };

        context.AttendanceRecords.Add(record);

        await context.SaveChangesAsync();

        return record.Id;
    }

    private async Task<List<PresencePrompt>> PromptsAsync()
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.PresencePrompts
            .AsNoTracking()
            .OrderBy(prompt => prompt.TriggeredAt)
            .ToListAsync();
    }

    [SkippableFact]
    public async Task SomebodyClockedInLongEnoughIsAsked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await SettingsAsync();
        await ClockedInAsync(minutesAgo: 40);

        await SweepAsync(provider);

        PresencePrompt prompt = Assert.Single(await PromptsAsync());

        Assert.Equal(_employeeId, prompt.EmployeeId);
        Assert.Equal(_tenantId, prompt.TenantId);
        Assert.Equal(PresencePromptOutcome.Pending, prompt.Outcome);
        Assert.Null(prompt.RespondedAt);

        // Taken from the settings at trigger time, not read back when judged.
        Assert.Equal(60, prompt.ResponseWindowSeconds);
    }

    // Off until somebody turns it on, and the sweep runs for every company either
    // way — so this is the case that runs 1,440 times a day for most of them.
    [SkippableFact]
    public async Task NobodyIsAskedWhilePresenceCheckingIsOff()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await SettingsAsync(enabled: false);
        await ClockedInAsync(minutesAgo: 40);

        await SweepAsync(provider);

        Assert.Empty(await PromptsAsync());
    }

    [SkippableFact]
    public async Task ACompanyThatNeverConfiguredItIsLeftAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ClockedInAsync(minutesAgo: 40);

        await SweepAsync(provider);

        Assert.Empty(await PromptsAsync());
    }

    [SkippableFact]
    public async Task SomebodyWhoJustClockedInIsNotAskedYet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await SettingsAsync();
        await ClockedInAsync(minutesAgo: 1);

        await SweepAsync(provider);

        Assert.Empty(await PromptsAsync());
    }

    [SkippableFact]
    public async Task SomebodyWhoHasClockedOutIsNotAsked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await SettingsAsync();
        await ClockedInAsync(minutesAgo: 40, clockedOut: true);

        await SweepAsync(provider);

        Assert.Empty(await PromptsAsync());
    }

    [SkippableFact]
    public async Task SomebodyOnABreakIsLeftAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await SettingsAsync(pauseDuringBreaks: true);
        await ClockedInAsync(minutesAgo: 40, onBreak: true);

        await SweepAsync(provider);

        Assert.Empty(await PromptsAsync());
    }

    [SkippableFact]
    public async Task ACompanyThatDoesNotPauseForBreaksStillAsks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await SettingsAsync(pauseDuringBreaks: false);
        await ClockedInAsync(minutesAgo: 40, onBreak: true);

        await SweepAsync(provider);

        Assert.Single(await PromptsAsync());
    }

    // The sweep runs every minute. A question already waiting is not asked again,
    // or a stretch away from the desk would arrive as a column of them.
    [SkippableFact]
    public async Task OnlyOneQuestionIsOpenAtATime()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await SettingsAsync();
        await ClockedInAsync(minutesAgo: 40);

        await SweepAsync(provider);
        await SweepAsync(provider);
        await SweepAsync(provider);

        Assert.Single(await PromptsAsync());
    }

    // The bug that would have made the issuer useless on its own: only reading your
    // own prompts closed a lapsed one, and a pending prompt blocks the next. Somebody
    // who never opened the app would have been asked once per shift, for ever.
    [SkippableFact]
    public async Task AQuestionNobodyAnsweredIsClosedAndFollowedByAnother()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await SettingsAsync();
        await ClockedInAsync(minutesAgo: 90);

        await SweepAsync(provider);

        PresencePrompt first = Assert.Single(await PromptsAsync());

        // Put its trigger far enough back that its window has run out.
        await using (MoteeDbContext context = fixture.CreateContext(_tenantId))
        {
            PresencePrompt stale = await context.PresencePrompts.SingleAsync();
            stale.TriggeredAt = DateTimeOffset.UtcNow.AddMinutes(-45);
            await context.SaveChangesAsync();
        }

        await SweepAsync(provider);

        List<PresencePrompt> prompts = await PromptsAsync();

        Assert.Equal(2, prompts.Count);
        Assert.Equal(PresencePromptOutcome.Missed, prompts.Single(p => p.Id == first.Id).Outcome);
        Assert.Equal(PresencePromptOutcome.Pending, prompts.Single(p => p.Id != first.Id).Outcome);
    }

    // There is no test here for unusable settings — a zero interval, a window of no
    // seconds, a maximum below the minimum. The table refuses all of them
    // (ck_presence_check_interval and ck_presence_check_window), so the row cannot be
    // written to arrange the case. The job still checks, because a guard that depends
    // on a constraint in another file should not depend on it silently, but there is
    // nothing to assert from here.
}
