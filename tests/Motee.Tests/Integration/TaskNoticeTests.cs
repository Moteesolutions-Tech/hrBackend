using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Work;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Notifications;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Domain.Work;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Telling somebody that work has landed on their list.
//
// The gap this closes was the plainest one left in the product: a manager wrote a task
// onto somebody's list and nothing told that person. They found out by opening the tasks
// screen and noticing a row that had not been there the day before — which is fine for
// somebody who lives on that screen and useless for everybody else.
//
// Two things are being pinned beyond "a notice appears". That a task written for
// yourself raises nothing, because that is the most common thing either task screen does
// and a bell for it would teach people to ignore the bell. And that the ask is taken back
// when the task is finished or deleted, which is what separates an ask from a message:
// RiskActionAssigned beside it does the same, for the same reason.
[Collection(PostgresCollection.Name)]
public class TaskNoticeTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(
            new DateOnly(2027, 1, 4).ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _managerId;
    private Guid _reportId;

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

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _managerId = await HireAsync(provider, "Bola");
        _reportId = await HireAsync(provider, "Ngozi", managerId: _managerId);

        await AccountAsync(_managerId, "bola");
        await AccountAsync(_reportId, "ngozi");

        await ActAsync(provider, _managerId);

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ITaskService Tasks(ServiceProvider provider) =>
        Resolve<ITaskService>(provider);

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2024, 1, 10),
        })).Employee!.Id;

    private async Task AccountAsync(Guid employeeId, string handle)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid userId = Guid.NewGuid();

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
            LastName = "Okafor",
            Email = $"{handle}-login@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}-LOGIN@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = _clock.GetUtcNow(),
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = MembershipStatus.Active,
            CreatedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();
    }

    private async Task ActAsync(ServiceProvider provider, Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid userId = await seed.TenantMemberships
            .Where(membership => membership.EmployeeId == employeeId
                && membership.TenantId == _tenantId)
            .Select(membership => membership.UserId)
            .FirstAsync();

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    // The notices sitting on somebody's bell, whatever their account.
    private async Task<List<Notification>> NoticesAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        List<Guid> accounts = await read.TenantMemberships
            .Where(membership => membership.EmployeeId == employeeId
                && membership.TenantId == _tenantId)
            .Select(membership => membership.UserId)
            .ToListAsync();

        return await read.Notifications
            .Where(notice => notice.Kind == NotificationKind.TaskAssigned
                && accounts.Contains(notice.UserId))
            .ToListAsync();
    }

    private static TaskItemRequest Asking(
        string title = "Review the Q1 headcount plan",
        Guid? assignee = null,
        TaskPriority priority = TaskPriority.Medium,
        DateOnly? dueOn = null) => new()
        {
            Title = title,
            AssigneeEmployeeId = assignee,
            Priority = priority,
            Category = "HR",
            DueOn = dueOn,
        };

    private async Task<TaskItemDto> AddedAsync(
        ServiceProvider provider,
        TaskItemRequest request)
    {
        TaskResult result = await Tasks(provider)
            .CreateAsync(request, Viewer.Themselves(_managerId));

        Assert.True(result.Succeeded, $"{result.Outcome} / {result.Refusal}");

        return result.Task!;
    }

    // ── the ask ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheAssigneeIsToldWhenSomebodyPutsWorkOnTheirList()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddedAsync(provider, Asking(assignee: _reportId));

        Notification notice = Assert.Single(await NoticesAsync(_reportId));

        Assert.Contains("Review the Q1 headcount plan", notice.Title, StringComparison.Ordinal);

        // Who gave it to them. A task that appears from nowhere is one somebody has to
        // go and ask about.
        Assert.Contains("Bola", notice.Body, StringComparison.Ordinal);
    }

    // The most common thing either task screen does, and the one case that must stay
    // silent: nobody needs a bell for a note they have just typed.
    [SkippableFact]
    public async Task ATaskSomebodyWroteForThemselvesTellsNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddedAsync(provider, Asking());

        Assert.Empty(await NoticesAsync(_managerId));
    }

    [SkippableFact]
    public async Task TheManagerWhoGaveItOutIsNotToldAboutTheirOwnInstruction()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddedAsync(provider, Asking(assignee: _reportId));

        Assert.Single(await NoticesAsync(_reportId));
        Assert.Empty(await NoticesAsync(_managerId));
    }

    [SkippableFact]
    public async Task ADueDateTravelsWithTheNotice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddedAsync(
            provider,
            Asking(assignee: _reportId, dueOn: new DateOnly(2027, 1, 11)));

        Notification notice = Assert.Single(await NoticesAsync(_reportId));

        Assert.Contains("11 January 2027", notice.Body, StringComparison.Ordinal);
    }

    // "No due date" is an option the form offers outright, so the body has to read
    // properly without one rather than saying "Due ".
    [SkippableFact]
    public async Task ATaskWithNoDueDateSaysNothingAboutOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddedAsync(provider, Asking(assignee: _reportId));

        Notification notice = Assert.Single(await NoticesAsync(_reportId));

        Assert.DoesNotContain("Due", notice.Body, StringComparison.Ordinal);
    }

    [SkippableTheory]
    [InlineData(TaskPriority.High, NotificationSeverity.Warning)]
    [InlineData(TaskPriority.Medium, NotificationSeverity.Info)]
    [InlineData(TaskPriority.Low, NotificationSeverity.Info)]
    public async Task HowLoudTheNoticeIsFollowsThePriority(
        TaskPriority priority,
        NotificationSeverity expected)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddedAsync(provider, Asking(assignee: _reportId, priority: priority));

        Assert.Equal(expected, Assert.Single(await NoticesAsync(_reportId)).Severity);
    }

    // ── taking the ask back ─────────────────────────────────────────────────

    [SkippableFact]
    public async Task FinishingTheTaskTakesBackTheAskOnIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        TaskItemDto task = await AddedAsync(provider, Asking(assignee: _reportId));

        Assert.Single(await NoticesAsync(_reportId));

        // The person it was given to ticks it off, which is the ordinary way this ends.
        await ActAsync(provider, _reportId);

        Assert.True((await Tasks(provider).CompleteAsync(task.Id)).Succeeded);

        Assert.Empty(await NoticesAsync(_reportId));
    }

    [SkippableFact]
    public async Task ReopeningItPutsItBackOnTheirBell()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        TaskItemDto task = await AddedAsync(provider, Asking(assignee: _reportId));

        await ActAsync(provider, _reportId);

        Assert.True((await Tasks(provider).CompleteAsync(task.Id)).Succeeded);
        Assert.Empty(await NoticesAsync(_reportId));

        Assert.True((await Tasks(provider).ReopenAsync(task.Id)).Succeeded);

        // Saying "not finished after all" is the other half of the same decision, so the
        // ask comes back rather than the work going quiet.
        Assert.Single(await NoticesAsync(_reportId));
    }

    [SkippableFact]
    public async Task DeletingTheTaskTakesTheNoticeWithIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        TaskItemDto task = await AddedAsync(provider, Asking(assignee: _reportId));

        Assert.Single(await NoticesAsync(_reportId));

        Assert.True((await Tasks(provider).DeleteAsync(task.Id)).Succeeded);

        // A bell pointing at a task that no longer exists is worse than no bell.
        Assert.Empty(await NoticesAsync(_reportId));
    }

    // Reopening something the person wrote for themselves still tells them nothing: the
    // rule is about who asked for the work, not about which verb was used.
    [SkippableFact]
    public async Task ReopeningYourOwnTaskStillTellsNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        TaskItemDto task = await AddedAsync(provider, Asking());

        Assert.True((await Tasks(provider).CompleteAsync(task.Id)).Succeeded);
        Assert.True((await Tasks(provider).ReopenAsync(task.Id)).Succeeded);

        Assert.Empty(await NoticesAsync(_managerId));
    }

    // ── the edges ───────────────────────────────────────────────────────────

    // The title column is varchar(200) and a task title may be 200 characters, so
    // "Task from Bola: " on the front overflows it. The insert would throw, and a notice
    // raised after the save has its failure swallowed — so the whole failure mode is
    // somebody silently never being told. Notifications.Fit is what stops it.
    [SkippableFact]
    public async Task ATaskWithAVeryLongTitleStillReachesThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddedAsync(
            provider,
            Asking(title: new string('a', TaskItems.LongestTitle), assignee: _reportId));

        Notification notice = Assert.Single(await NoticesAsync(_reportId));

        // Fully qualified: inside Motee.Tests.Notifications the bare name resolves to
        // that namespace rather than to the domain class.
        Assert.True(
            notice.Title.Length <= Domain.Notifications.Notifications.LongestTitle,
            $"Title was {notice.Title.Length} characters.");
    }

    // Somebody on the payroll who has never been given a login. The task is still
    // theirs and the write must not fail for want of somebody to tell.
    [SkippableFact]
    public async Task ATaskForSomebodyWithNoAccountIsStillWritten()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid loginless = await HireAsync(provider, "Chidi", managerId: _managerId);

        TaskItemDto task = await AddedAsync(provider, Asking(assignee: loginless));

        Assert.Equal(loginless, task.AssigneeEmployeeId);
        Assert.Empty(await NoticesAsync(loginless));
    }

    // An ordinary employee is sent to their own list rather than to the HR console,
    // which sits behind screens they have no reason to reach. The same per-recipient
    // rule WorkforceRiskNotices applies.
    [SkippableFact]
    public async Task AnOrdinaryEmployeeIsSentToTheirOwnTaskList()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AddedAsync(provider, Asking(assignee: _reportId));

        Assert.Equal(
            Domain.Common.ClientRoutes.MyTasks,
            Assert.Single(await NoticesAsync(_reportId)).Href);
    }

    // Two tasks are two asks. Clearing is keyed on the task, so finishing one must not
    // take the other off their list.
    [SkippableFact]
    public async Task FinishingOneTaskLeavesTheOtherAskStanding()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        TaskItemDto first = await AddedAsync(
            provider, Asking(title: "Write the job advert", assignee: _reportId));

        await AddedAsync(
            provider, Asking(title: "Book the interview room", assignee: _reportId));

        Assert.Equal(2, (await NoticesAsync(_reportId)).Count);

        await ActAsync(provider, _reportId);

        Assert.True((await Tasks(provider).CompleteAsync(first.Id)).Succeeded);

        Notification left = Assert.Single(await NoticesAsync(_reportId));

        Assert.Contains("Book the interview room", left.Title, StringComparison.Ordinal);
    }
}
