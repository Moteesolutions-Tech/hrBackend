using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Notifications;
using Motee.Application.Organisation;
using Motee.Application.Sickness;
using Motee.Domain.Approvals;
using Motee.Domain.Employees;
using Motee.Domain.Notifications;
using Motee.Domain.Organisation;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Who actually gets told.
//
// Both scheme builders offer a picker of roles to notify, and the four lists it
// saves — notifyOnSick, notifyOnReturn, notifyOnRequest, notifyOnApproval — were
// stored, returned on a read, and read by nothing. A company could pick exactly
// who should hear when somebody is off and nobody would hear anything.
//
// The frontend fires its own notifications into its Redux store, which is the mock
// layer this backend replaces: reporting an absence through the API told nobody at
// all. These tests are about the server doing it, so they assert against the
// notification rows a recipient would actually see in their bell.
[Collection(PostgresCollection.Name)]
public class SchemeNotifyTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _employeeId;
    private Guid _managerId;
    private Guid _managerUserId;
    private Guid _hrUserId;

    // Three accounts, because "who was told" is only a real question when there is
    // somebody who should not have been: the employee's own manager, an HR manager
    // who holds the seeded HR Manager level, and the owner.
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
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _managerId = await EmployeeAsync(provider, "Mo", "Manager", "mo@acme.com", departmentId);

        _employeeId = await EmployeeAsync(
            provider, "Ada", "Adeyemi", "ada@acme.com", departmentId, managerId: _managerId);

        Guid hrEmployeeId = await EmployeeAsync(
            provider, "Hana", "Hart", "hana@acme.com", departmentId);

        _managerUserId = await AccountAsync(provider, _managerId, "mo@acme.com");
        _hrUserId = await AccountAsync(provider, hrEmployeeId, "hana@acme.com", "hrManager");

        return provider;
    }

    private static async Task<Guid> EmployeeAsync(
        ServiceProvider provider,
        string first,
        string last,
        string email,
        Guid departmentId,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = last,
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2020, 1, 10),
        })).Employee!.Id;

    // An account linked to the employee record, because notifications are addressed
    // to users and somebody in the org chart without a login cannot be told
    // anything. Written directly: the invitation flow sends email and this is about
    // who hears, not about how they were onboarded.
    private async Task<Guid> AccountAsync(
        ServiceProvider provider,
        Guid employeeId,
        string email,
        string? templateSlug = null)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            FirstName = email.Split('@')[0],
            LastName = "Account",
            CreatedAt = _clock.GetUtcNow(),
        });

        // Ties this account to the company: ICurrentEmployee reads the membership.
        seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = Motee.Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        if (templateSlug is not null)
        {
            Guid levelId = await seed.AccessLevels
                .Where(level => level.TemplateSlug == templateSlug)
                .Select(level => level.Id)
                .FirstAsync();

            seed.UserAccessLevels.Add(new Motee.Domain.Authorization.UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = userId,
                AccessLevelId = levelId,
                AssignedAt = _clock.GetUtcNow(),
            });
        }

        await seed.SaveChangesAsync();

        _ = provider;

        return userId;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ISicknessService Sickness(ServiceProvider provider) =>
        Resolve<ISicknessService>(provider);

    // Read straight from the table rather than through MineAsync, so one assertion
    // can ask about everybody at once instead of signing in as each of them.
    private async Task<List<Notification>> RaisedAsync(NotificationKind kind)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Notifications
            .AsNoTracking()
            .Where(notification => notification.Kind == kind)
            .ToListAsync();
    }

    private async Task<List<Guid>> ToldAsync(NotificationKind kind) =>
        [.. (await RaisedAsync(kind)).Select(notification => notification.UserId)];

    private static SicknessSchemeRequest Scheme(
        IReadOnlyList<string>? notifyOnSick = null,
        IReadOnlyList<string>? notifyOnReturn = null) => new()
        {
            Name = "Company Sick Pay",
            Status = SicknessSchemeStatus.Active,
            Period = EntitlementPeriod.Rolling,
            RollingMonths = 12,
            Unit = EntitlementUnit.ContractedDays,
            FullTimeDaysPerWeek = 5,
            FullTimeWeeklyHours = 40,
            SelfCertDays = 7,
            OccupationalHealthAfterDays = 28,
            NotifyOnSick = notifyOnSick ?? [],
            NotifyOnReturn = notifyOnReturn ?? [],
            Steps =
            [
                new SicknessSchemeStep { Label = "Sick at full pay", Amount = 22, PayPercent = 100 },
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

    private async Task<Guid> ReportAsync(ServiceProvider provider)
    {
        SicknessResult reported = await Sickness(provider).ReportAsync(new SicknessRequest
        {
            EmployeeId = _employeeId,
            StartDate = Today.AddDays(-2),
            Reason = SicknessReason.ColdOrFlu,
        });

        Assert.True(reported.Succeeded, $"{reported.Outcome} {reported.Refusal}");

        return reported.Record!.Id;
    }

    // ── notifyOnSick ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AManagerOnlySchemeTellsTheManagerAndNobodyElse()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(notifyOnSick: ["line_manager"]));
        await ReportAsync(provider);

        Assert.Equal([_managerUserId], await ToldAsync(NotificationKind.SicknessReported));
    }

    // The same event, a different list. Asserted alongside the test above because
    // one list producing a different set from another is the whole claim.
    [SkippableFact]
    public async Task AnHrSchemeTellsHrAndNotTheManager()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(notifyOnSick: ["hr_contact"]));
        await ReportAsync(provider);

        List<Guid> told = await ToldAsync(NotificationKind.SicknessReported);

        Assert.Equal([_hrUserId], told);
        Assert.DoesNotContain(_managerUserId, told);
    }

    [SkippableFact]
    public async Task AnEmptyListTellsNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(notifyOnSick: []));
        await ReportAsync(provider);

        Assert.Empty(await ToldAsync(NotificationKind.SicknessReported));
    }

    [SkippableFact]
    public async Task TheAdministratorTokenReachesTheOwnerWhoHoldsNoAccessLevel()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(notifyOnSick: ["administrator"]));
        await ReportAsync(provider);

        Assert.Contains(_ownerUserId, await ToldAsync(NotificationKind.SicknessReported));
    }

    [SkippableFact]
    public async Task TheEmployeeTokenTellsTheSubjectThemselves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid theirUserId = await AccountAsync(provider, _employeeId, "ada.login@acme.com");

        await EnrolAsync(provider, Scheme(notifyOnSick: ["employee"]));
        await ReportAsync(provider);

        Assert.Equal([theirUserId], await ToldAsync(NotificationKind.SicknessReported));
    }

    // Nobody is enrolled on a sickness scheme in most tenants — there is no sickness
    // scheme seeder, so until a company builds one there is nothing to be on. The
    // client's own fallback is to tell the manager and HR, written as
    // `!scheme || scheme.notifyOnSick.includes(...)`, and silence would be the
    // wrong way to be wrong here.
    [SkippableFact]
    public async Task WithNoSchemeTheManagerAndHrAreStillTold()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ReportAsync(provider);

        List<Guid> told = await ToldAsync(NotificationKind.SicknessReported);

        Assert.Contains(_managerUserId, told);
        Assert.Contains(_hrUserId, told);
    }

    // The body is read by whoever was listed — a manager, a payroll clerk, an HR
    // admin. The same rule the approval summary follows: dates, never the reason.
    [SkippableFact]
    public async Task TheNoticeCarriesNoDiagnosis()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(notifyOnSick: ["line_manager"]));
        await ReportAsync(provider);

        Notification notice = Assert.Single(await RaisedAsync(NotificationKind.SicknessReported));

        Assert.Contains("Ada Adeyemi", notice.Title);
        Assert.DoesNotContain("cold", notice.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("flu", notice.Body, StringComparison.OrdinalIgnoreCase);
    }

    // Reporting the same absence twice must not double somebody's bell. The
    // idempotence key is kind, recipient and subject, and the subject is the record.
    [SkippableFact]
    public async Task TheSameAbsenceTellsSomebodyOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(notifyOnSick: ["line_manager"]));

        Guid recordId = await ReportAsync(provider);

        // Asserted before the duplicate, so this cannot pass by nothing having
        // been raised in the first place.
        Assert.Single(await RaisedAsync(NotificationKind.SicknessReported));

        // The same record returning to work and being reported again is not a
        // scenario; raising the notice twice directly is what a retry looks like.
        bool second = await Resolve<INotificationService>(provider).RaiseAsync(
            new RaiseNotificationRequest
            {
                TenantId = _tenantId,
                UserId = _managerUserId,
                Kind = NotificationKind.SicknessReported,
                Title = "Ada Adeyemi reported sick",
                Body = "again",
                SubjectId = recordId,
            });

        Assert.False(second, "The second raise should have been refused as a duplicate.");
        Assert.Single(await RaisedAsync(NotificationKind.SicknessReported));
    }

    // ── notifyOnReturn ─────────────────────────────────────────────────────

    // A separate list on the same scheme, so this also pins that the two do not
    // bleed into each other: the return list is read on return, not the sick one.
    [SkippableFact]
    public async Task TheReturnListIsReadOnReturnAndTheSickListIsNot()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(
            notifyOnSick: ["hr_contact"], notifyOnReturn: ["line_manager"]));

        Guid recordId = await ReportAsync(provider);

        SicknessResult returned = await Sickness(provider).ReturnAsync(
            recordId,
            new ReturnRequest
            {
                LastSickDay = Today.AddDays(-1),
                ReturnDate = Today,
            });

        Assert.True(returned.Succeeded, $"{returned.Outcome} {returned.Refusal}");

        Assert.Equal([_managerUserId], await ToldAsync(NotificationKind.SicknessReturned));
        Assert.Equal([_hrUserId], await ToldAsync(NotificationKind.SicknessReported));
    }

    [SkippableFact]
    public async Task AReturnWithAnInterviewStillDueSaysSo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Scheme(notifyOnReturn: ["line_manager"]));

        Guid recordId = await ReportAsync(provider);

        await Sickness(provider).ReturnAsync(
            recordId,
            new ReturnRequest { LastSickDay = Today.AddDays(-1), ReturnDate = Today });

        Notification notice = Assert.Single(await RaisedAsync(NotificationKind.SicknessReturned));

        Assert.Contains("interview", notice.Body, StringComparison.OrdinalIgnoreCase);
    }

    // ── leave ──────────────────────────────────────────────────────────────
    //
    // The same two lists one module over. A new tenant does have a leave scheme —
    // LeaveSeeder creates a system one, unlike sickness — but nobody is enrolled
    // on it, so these exercise the fallback as well as an explicit list.

    private async Task<Guid> SubmitLeaveAsync(ServiceProvider provider)
    {
        Guid annualTypeId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual")
                .Select(type => type.Id)
                .FirstAsync();
        }

        // Thirty days out: clear of the seeded 14-day notice rule, and inside the
        // same leave year so the entitlement has accrued.
        DateOnly start = Today.AddDays(30);

        Application.Leave.LeaveRequestResult submitted =
            await Resolve<Application.Leave.ILeaveRequestService>(provider).SubmitAsync(
                new Application.Leave.LeaveRequestSubmission
                {
                    EmployeeId = _employeeId,
                    LeaveTypeId = annualTypeId,
                    StartDate = start,
                    EndDate = start.AddDays(2),
                    Reason = "Holiday",
                });

        Assert.True(submitted.Succeeded, $"{submitted.Outcome} {submitted.Reason}");

        return submitted.Request!.Id;
    }

    [SkippableFact]
    public async Task ALeaveRequestTellsTheManagerByDefault()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SubmitLeaveAsync(provider);

        Assert.Contains(_managerUserId, await ToldAsync(NotificationKind.LeaveRequested));
    }

    // A company with no leave chain has its leave approved on submission. The observer
    // never fires for that — there is no chain to settle — which would make the one case
    // with an immediate answer the one case nobody is told about.
    //
    // That state has to be arranged now rather than assumed. A fresh tenant used to have
    // no leave chain, which was the bug the web app team reported: every holiday
    // self-approved and no manager saw one. Registration seeds one, so this removes it to
    // reach the branch — still reachable by a company that deletes its own chain, and by
    // every tenant that registered before the chain was seeded.
    [SkippableFact]
    public async Task LeaveApprovedOnSubmissionStillTellsSomebody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid theirUserId = await AccountAsync(provider, _employeeId, "ada.login@acme.com");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            await seed.ApprovalTemplates
                .Where(template => template.DocumentType == ApprovalDocumentTypes.LeaveRequest)
                .ExecuteDeleteAsync();
        }

        await SubmitLeaveAsync(provider);

        List<Notification> decided = await RaisedAsync(NotificationKind.LeaveDecided);

        // The fallback list is employee + HR contact.
        Assert.Contains(theirUserId, decided.Select(notice => notice.UserId));
        Assert.Contains(_hrUserId, decided.Select(notice => notice.UserId));

        Assert.All(decided, notice => Assert.Contains("approved", notice.Title));
    }

    [SkippableFact]
    public async Task TheLeaveNoticeNamesTheLeaveTypeAndTheDates()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SubmitLeaveAsync(provider);

        Notification notice = Assert.Single(await RaisedAsync(NotificationKind.LeaveRequested));

        Assert.Contains("Ada Adeyemi", notice.Title);
        Assert.Contains("Annual Leave", notice.Title);

        // Thursday 30 July to Saturday 1 August: three calendar days, two working
        // ones. The body carries what the request actually costs them, which is the
        // figure the engine worked out and not the span.
        Assert.Contains("30 Jul 2026 to 01 Aug 2026", notice.Body);
        Assert.Contains("2 day(s)", notice.Body);
    }

    // The explicit list, so this is not only testing the fallback.
    [SkippableFact]
    public async Task ALeaveSchemeListDecidesWhoHears()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Domain.Leave.LeaveScheme scheme = await seed.LeaveSchemes.FirstAsync();

            scheme.NotifyOnRequest = ["administrator"];

            seed.LeaveSchemeEnrolments.Add(new Domain.Leave.LeaveSchemeEnrolment
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = _employeeId,
                SchemeId = scheme.Id,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                EnrolledAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        await SubmitLeaveAsync(provider);

        List<Guid> told = await ToldAsync(NotificationKind.LeaveRequested);

        // administrator reaches the owner, and not the manager the fallback
        // would have told.
        Assert.Contains(_ownerUserId, told);
        Assert.DoesNotContain(_managerUserId, told);
    }
}
