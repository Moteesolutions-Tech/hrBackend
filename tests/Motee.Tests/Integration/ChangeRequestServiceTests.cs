using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Attendance;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Skills;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Skills;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// An employee asking for their own details to be corrected, and HR deciding.
//
// The behaviour that matters most is that approving writes the field. What this
// replaces kept requests in a JSON file on the web server and applied an approved
// change as a client-side override laid over the employee it had loaded — so the record
// never moved, and the next person to open the profile saw the old value. Several tests
// below exist only to pin that the record actually changes.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class ChangeRequestServiceTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _adaId;
    private Guid _adaUserId;
    private Guid _benId;
    private Guid _benUserId;
    private Guid _hrUserId;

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
        _hrUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _adaId = await HireAsync(provider, "Ada");
        _benId = await HireAsync(provider, "Ben");

        _adaUserId = await AccountAsync(_adaId, "ada");
        _benUserId = await AccountAsync(_benId, "ben");

        ActAs(provider, _adaUserId);

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IChangeRequestService Service(ServiceProvider provider) =>
        Resolve<IChangeRequestService>(provider);

    // ── a skill request outliving an unrelated save ─────────────────────────
    //
    // The case the frontend found. A request names the row it is about by RecordId,
    // which for a skill is EmployeeSkill.Id. Saving an employee's skills used to delete
    // every row and reinsert with fresh guids, so adding any unrelated skill to that
    // person renumbered the row the request was about and the approval could no longer
    // find it — an employee asked to change their Excel level, HR added something else,
    // and the request became unapprovable although the employee still held Excel.

    [SkippableFact]
    public async Task ASkillRequestSurvivesSomebodyElseSavingThatEmployeesSkills()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid excel = await SkillAsync(provider, "Excel");
        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything,
            _adaId,
            [new EmployeeSkillRequest { SkillId = excel, Proficiency = SkillProficiency.Awareness }]);

        Guid rowId = Assert.Single(
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!).Id;

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Skill,
                Action = ProfileRecordAction.Change,
                RecordId = rowId,
                Record = new ProfileRecordPayload
                {
                    SkillId = excel,
                    SkillProficiency = SkillProficiency.Advanced,
                },
                Reason = "I have been doing a lot more of this.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        // Meanwhile HR adds an unrelated skill. Excel is untouched and still held.
        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything,
            _adaId,
            [
                new EmployeeSkillRequest { SkillId = excel, Proficiency = SkillProficiency.Awareness },
                new EmployeeSkillRequest { SkillId = cloud, Proficiency = SkillProficiency.Expert },
            ]);

        ActAs(provider, _hrUserId);

        ChangeRequestResult approved = await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything);

        Assert.True(approved.Succeeded, $"{approved.Outcome} {approved.Reason}");

        IReadOnlyList<Motee.Application.Skills.EmployeeSkillDto> held =
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!;

        Assert.Equal(
            SkillProficiency.Advanced,
            held.Single(row => row.SkillId == excel).Proficiency);

        // And the unrelated one is still there, at what HR set.
        Assert.Equal(
            SkillProficiency.Expert,
            held.Single(row => row.SkillId == cloud).Proficiency);
    }

    private static Motee.Application.Skills.ISkillService Skills(ServiceProvider provider) =>
        Resolve<Motee.Application.Skills.ISkillService>(provider);

    private static async Task<Guid> SkillAsync(ServiceProvider provider, string name)
    {
        SkillResult created = await Skills(provider)
            .CreateAsync(new SkillRequest { Name = name, Category = SkillCategory.Technical });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Skill!.Id;
    }

    // ── requests about a row, rather than a field ───────────────────────────
    //
    // Qualifications, languages, career aspirations and skills are lists on the profile,
    // not fields on it. "Change the grade of my second degree" has no field key, which is
    // why these go through their own path — and why the approval has to write a row.

    [SkippableFact]
    public async Task AQualificationIsAddedByRequestAndApproval()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Add,
                Record = new ProfileRecordPayload
                {
                    Title = "BSc Computer Science",
                    Institution = "University of Lagos",
                    Grade = "2:1",
                    AwardedOn = new DateOnly(2018, 7, 1),
                },
                Reason = "Finished my degree.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");
        Assert.Equal("Add a qualification", raised.Request!.Label);
        Assert.Equal("BSc Computer Science", raised.Request.Record!.Title);

        // Nothing on the profile yet. The request is a request.
        Assert.Empty(await QualificationsAsync(_adaId));

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request.Id, Viewer.Everything)).Succeeded);

        EmployeeQualification added = Assert.Single(await QualificationsAsync(_adaId));

        Assert.Equal("BSc Computer Science", added.Title);
        Assert.Equal("University of Lagos", added.Institution);
        Assert.Equal("2:1", added.Grade);
        Assert.Equal(_adaId, added.EmployeeId);
    }

    // The whole reason this path exists: the approval writes the row. A request recorded
    // as approved whose row never moved is worse than a failure — nothing afterwards
    // notices, which is exactly what the client-side override map used to do.
    [SkippableFact]
    public async Task ApprovingAChangeRewritesTheRow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid qualificationId = await SeedQualificationAsync(_adaId, "BSc Computer Science", "2:2");

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Change,
                RecordId = qualificationId,
                Record = new ProfileRecordPayload
                {
                    Title = "BSc Computer Science",
                    Grade = "2:1",
                },
                Reason = "The transcript says 2:1.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything)).Succeeded);

        EmployeeQualification changed = Assert.Single(await QualificationsAsync(_adaId));

        Assert.Equal(qualificationId, changed.Id);
        Assert.Equal("2:1", changed.Grade);
    }

    [SkippableFact]
    public async Task ApprovingARemovalTakesTheRowAway()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid qualificationId = await SeedQualificationAsync(_adaId, "Typo Degree", null);

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Remove,
                RecordId = qualificationId,
                Reason = "I entered this twice.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");
        Assert.Equal("Remove a qualification", raised.Request!.Label);

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request.Id, Viewer.Everything)).Succeeded);

        Assert.Empty(await QualificationsAsync(_adaId));
    }

    // Somebody else's row. The check is what stops a request being a way to write onto
    // another person's profile through an approval nobody reads closely.
    [SkippableFact]
    public async Task ARowOnSomebodyElsesProfileCannotBeRequested()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid bensQualification = await SeedQualificationAsync(_benId, "MSc Finance", "Merit");

        ActAs(provider, _adaUserId);

        Assert.Equal(
            ChangeRequestOutcome.RecordNotFound,
            (await Service(provider).RaiseRecordAsync(new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Remove,
                RecordId = bensQualification,
                Reason = "Not mine to remove.",
            })).Outcome);
    }

    // Raised against a row, then the row goes. The approval must not quietly create one
    // with the employee's proposed contents and none of the fields they could not set.
    [SkippableFact]
    public async Task ApprovingAChangeToARowThatHasGoneIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid qualificationId = await SeedQualificationAsync(_adaId, "BSc", "2:2");

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Change,
                RecordId = qualificationId,
                Record = new ProfileRecordPayload { Title = "BSc", Grade = "2:1" },
                Reason = "Transcript.",
            });

        await using (MoteeDbContext context = fixture.CreateContext(_tenantId))
        {
            context.EmployeeQualifications.RemoveRange(
                await context.EmployeeQualifications
                    .Where(row => row.Id == qualificationId)
                    .ToListAsync());

            await context.SaveChangesAsync();
        }

        ActAs(provider, _hrUserId);

        ChangeRequestResult approved = await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything);

        Assert.Equal(ChangeRequestOutcome.RecordNotFound, approved.Outcome);

        // Still waiting, not silently decided: an unapplicable row is something to go
        // back to the employee about.
        Assert.Empty(await QualificationsAsync(_adaId));
    }

    // A qualification with no title is not a qualification. Refused at approval, so the
    // reviewer sees what was asked for rather than the employee being stopped mid-
    // explanation.
    [SkippableFact]
    public async Task AnUnapplicableRowIsRefusedAtApprovalAndStaysPending()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Add,
                Record = new ProfileRecordPayload { Institution = "Somewhere" },
                Reason = "Adding my degree.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        Assert.Equal(
            ChangeRequestOutcome.RecordRefused,
            (await Service(provider).ApproveAsync(raised.Request!.Id, Viewer.Everything)).Outcome);

        Assert.Empty(await QualificationsAsync(_adaId));

        Assert.Equal(
            ChangeRequestStatus.Pending,
            Assert.Single(await Service(provider).ForEmployeeAsync(_adaId)).Status);
    }

    // Additions are not one-at-a-time. Two new skills are two different things to ask
    // for, and the duplicate guard exists to stop two decisions landing on one *row* —
    // an addition has no row yet, so there is nothing for a second one to collide with.
    [SkippableFact]
    public async Task SeveralAdditionsCanBePendingAtOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        Assert.True((await Service(provider).RaiseRecordAsync(new RaiseRecordChangeRequest
        {
            Kind = ProfileRecordKind.Qualification,
            Action = ProfileRecordAction.Add,
            Record = new ProfileRecordPayload { Title = "BSc Computer Science" },
            Reason = "First degree.",
        })).Succeeded);

        ChangeRequestResult second = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Add,
                Record = new ProfileRecordPayload { Title = "MSc Machine Learning" },
                Reason = "Second degree.",
            });

        Assert.True(second.Succeeded, $"{second.Outcome} {second.Reason}");

        Assert.Equal(2, (await Service(provider).ForEmployeeAsync(_adaId)).Count);
    }

    // An approved change puts the qualification back to unverified.
    //
    // The verification attested to the claim as it was. Somebody who gets "BSc, 2:2"
    // verified and then has the grade changed to a 2:1 has a verified 2:1 that nobody
    // checked — which is the one thing a verification is for.
    [SkippableFact]
    public async Task ApprovingAChangeSendsAVerifiedQualificationBackForChecking()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid qualificationId = await SeedQualificationAsync(
            _adaId, "BSc Computer Science", "2:2", QualificationVerification.Verified);

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Change,
                RecordId = qualificationId,
                Record = new ProfileRecordPayload
                {
                    Title = "BSc Computer Science",
                    Grade = "2:1",
                },
                Reason = "The transcript says 2:1.",
            });

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything)).Succeeded);

        EmployeeQualification changed = Assert.Single(await QualificationsAsync(_adaId));

        Assert.Equal("2:1", changed.Grade);
        Assert.Equal(QualificationVerification.SelfDeclared, changed.Verification);
    }

    // Two open requests on one row would leave the queue with the same decision twice,
    // and the second approval would overwrite the first or apply to a row it removed.
    [SkippableFact]
    public async Task OneOpenRequestPerRow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid qualificationId = await SeedQualificationAsync(_adaId, "BSc", "2:2");

        ActAs(provider, _adaUserId);

        RaiseRecordChangeRequest request = new()
        {
            Kind = ProfileRecordKind.Qualification,
            Action = ProfileRecordAction.Change,
            RecordId = qualificationId,
            Record = new ProfileRecordPayload { Title = "BSc", Grade = "2:1" },
            Reason = "Transcript.",
        };

        Assert.True((await Service(provider).RaiseRecordAsync(request)).Succeeded);

        Assert.Equal(
            ChangeRequestOutcome.AlreadyPending,
            (await Service(provider).RaiseRecordAsync(request)).Outcome);
    }

    // A language, to pin that the path is not qualification-shaped by accident.
    [SkippableFact]
    public async Task ALanguageIsAddedTheSameWay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Language,
                Action = ProfileRecordAction.Add,
                Record = new ProfileRecordPayload
                {
                    Language = "Yoruba",
                    LanguageProficiency = LanguageProficiency.Native,
                },
                Reason = "First language.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything)).Succeeded);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        EmployeeLanguage added = await context.EmployeeLanguages
            .FirstAsync(row => row.EmployeeId == _adaId);

        Assert.Equal("Yoruba", added.Language);
        Assert.Equal(LanguageProficiency.Native, added.Proficiency);
    }

    // The shape rules: an addition names no row, a change and a removal do, and a removal
    // proposes nothing.
    [SkippableFact]
    public async Task AMalformedRecordRequestIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        // An addition with no row to add.
        Assert.Equal(
            ChangeRequestOutcome.RecordRefused,
            (await Service(provider).RaiseRecordAsync(new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Add,
                Reason = "Nothing attached.",
            })).Outcome);

        // A change naming no row.
        Assert.Equal(
            ChangeRequestOutcome.RecordRefused,
            (await Service(provider).RaiseRecordAsync(new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.Qualification,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload { Title = "BSc" },
                Reason = "Which one?",
            })).Outcome);
    }

    private async Task<List<EmployeeQualification>> QualificationsAsync(Guid employeeId)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.EmployeeQualifications
            .Where(row => row.EmployeeId == employeeId)
            .ToListAsync();
    }

    private async Task<Guid> SeedQualificationAsync(
        Guid employeeId,
        string title,
        string? grade,
        QualificationVerification verification = QualificationVerification.SelfDeclared)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        context.EmployeeQualifications.Add(new EmployeeQualification
        {
            Id = id,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Title = title,
            Grade = grade,
            Verification = verification,
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

        await context.SaveChangesAsync();

        return id;
    }

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 10),
        })).Employee!.Id;

    private async Task<Guid> AccountAsync(Guid employeeId, string handle)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = handle,
            LastName = "Adeyemi",
            Email = $"{handle}@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}@ACME.COM",
            EmailConfirmed = true,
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

        await seed.SaveChangesAsync();

        return userId;
    }

    private static RaiseChangeRequest Asking(
        string field = "preferredName",
        string? value = "Addie",
        string reason = "Everyone calls me this.") =>
        new() { Field = field, RequestedValue = value, Reason = reason };

    private async Task<Employee> AdaAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Employees.AsNoTracking().FirstAsync(row => row.Id == _adaId);
    }

    // ── whose requests a caller may see and decide ──────────────────────────
    //
    // The queue is gated on Edit of organization.employees, which the seeded Line Manager
    // level holds with reach over their direct reports. Nothing narrowed it, so a manager
    // could list every pending request in the company — and the fields on offer include
    // the bank and identity blocks, so that is everybody's account number waiting to be
    // changed.
    //
    // The decisions were the worse half: approving applies the change to the employee's
    // record, so an unnarrowed ApproveAsync is a write to somebody else's bank details by
    // anybody holding the module.
    //
    // The per-employee read is already narrowed, at the controller, through the same
    // reach as the profile — see EmployeesController.ChangeRequests. This is about the
    // queue and the two decisions.

    private static Viewer Managing(Guid employeeId) =>
        Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, employeeId);

    private async Task<(Guid ManagerId, Guid TheirsId, Guid ElsewhereId)> TeamAsync(
        ServiceProvider provider)
    {
        Guid managerId = await HireAsync(provider, "Mide");
        Guid theirsId = await HireAsync(provider, "Tunde", managerId);

        Guid theirUserId = await AccountAsync(theirsId, "tunde");

        // Tunde asks for something, and so does Ben — who reports to nobody here.
        ActAs(provider, theirUserId);
        Guid theirs = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        ActAs(provider, _benUserId);
        Guid elsewhere = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        return (managerId, theirs, elsewhere);
    }

    [SkippableFact]
    public async Task AManagerSeesOnlyTheirOwnReportsRequestsInTheQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        (Guid managerId, Guid theirs, _) = await TeamAsync(provider);

        // Both are in the queue for somebody who may see the company.
        Assert.Equal(
            2,
            (await Service(provider).ListAsync(
                new ChangeRequestQuery(), Viewer.Everything)).TotalItems);

        PagedResult<ChangeRequestDto> mine = await Service(provider).ListAsync(
            new ChangeRequestQuery(), Managing(managerId));

        Assert.Equal(theirs, Assert.Single(mine.Items).Id);
    }

    // The one that matters most: approving writes the field onto the employee's record.
    [SkippableFact]
    public async Task AManagerCannotApproveARequestOutsideTheirReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        (Guid managerId, Guid theirs, Guid elsewhere) = await TeamAsync(provider);

        ActAs(provider, _hrUserId);

        Assert.Equal(
            ChangeRequestOutcome.NotFound,
            (await Service(provider).ApproveAsync(elsewhere, Managing(managerId))).Outcome);

        Assert.Equal(
            ChangeRequestOutcome.NotFound,
            (await Service(provider).RejectAsync(
                elsewhere, "No.", Managing(managerId))).Outcome);

        // Their own report's request still goes through, so this narrows rather than
        // simply breaking the queue.
        Assert.True(
            (await Service(provider).ApproveAsync(theirs, Managing(managerId))).Succeeded);
    }

    // Refusing an out-of-reach decision is only half of it: the change must not have
    // been written. A refusal that still moved the record would be the worst outcome.
    [SkippableFact]
    public async Task ARefusedDecisionLeavesTheRecordAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        (Guid managerId, _, Guid elsewhere) = await TeamAsync(provider);

        ActAs(provider, _hrUserId);

        await Service(provider).ApproveAsync(elsewhere, Managing(managerId));

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Employee ben = await read.Employees.AsNoTracking().FirstAsync(row => row.Id == _benId);

        Assert.Null(ben.PreferredName);

        Assert.Equal(
            ChangeRequestStatus.Pending,
            (await read.EmployeeChangeRequests.AsNoTracking()
                .FirstAsync(row => row.Id == elsewhere)).Status);
    }

    // ── the fields on offer ─────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheFieldListCarriesLabelsAndCurrentValues()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IReadOnlyList<RequestableFieldDto> fields = await Service(provider).FieldsAsync();

        RequestableFieldDto phone = fields.First(field => field.Key == "phone");

        Assert.Equal("Phone number", phone.Label);
        Assert.Equal(ProfileFieldGroup.Contact, phone.Group);
        Assert.Equal("08012345678", phone.CurrentValue);

        // Bank and identity sit on their own blocks, which do not exist yet for a new
        // hire. Reading them is empty rather than a failure, and reading must not
        // create the rows — see the next test.
        Assert.Contains(fields, field => field.Key == "accountNumber");
        Assert.Null(fields.First(field => field.Key == "accountNumber").CurrentValue);
    }

    // Drawing a form must not write to the database. Without this, every employee who
    // ever opened the page would leave an empty bank-details row behind.
    [SkippableFact]
    public async Task ReadingTheFieldListCreatesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Service(provider).FieldsAsync();

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Empty(read.EmployeeBankDetails);
        Assert.Empty(read.EmployeeIdentityDocuments);
    }

    // ── the profile photo ───────────────────────────────────────────────────
    //
    // A photo is a field like the others here, deliberately. An employee changing their
    // own picture goes through an approval; HR changing it for them does not, and that
    // path lives in EmployeePhotoTests.
    //
    // What makes it unlike the rest is that the value is a stored file's id rather than
    // something typed, so the catalogue entry parses a guid and the raise checks that the
    // guid names a photo uploaded for that person. Both halves matter: without the parse
    // an approval would write nonsense into avatar_file_id, and without the check an
    // employee could put any file in the company behind their own name and get a signed
    // link to it from the directory.

    [SkippableFact]
    public async Task ThePhotoIsOneOfTheFieldsAnEmployeeCanAskToChange()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IReadOnlyList<RequestableFieldDto> fields = await Service(provider).FieldsAsync();

        RequestableFieldDto photo = fields.First(field => field.Key == "photoUrl");

        Assert.Equal("Profile photo", photo.Label);
        Assert.Equal(ProfileFieldGroup.Personal, photo.Group);
        Assert.Null(photo.CurrentValue);
    }

    [SkippableFact]
    public async Task APhotoChangeWaitsForApprovalRatherThanTakingEffect()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        Guid fileId = await PhotoAsync(_adaId);

        ChangeRequestResult raised = await Service(provider).RaiseAsync(PhotoRequest(fileId));

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");
        Assert.Equal(ChangeRequestStatus.Pending, raised.Request!.Status);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Employee ada = await read.Employees.AsNoTracking().FirstAsync(row => row.Id == _adaId);

        Assert.Null(ada.AvatarFileId);
    }

    [SkippableFact]
    public async Task ApprovingAPhotoRequestPutsItOnTheRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        Guid fileId = await PhotoAsync(_adaId);

        ChangeRequestResult raised = await Service(provider).RaiseAsync(PhotoRequest(fileId));

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        ChangeRequestResult approved = await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything);

        Assert.True(approved.Succeeded, $"{approved.Outcome} {approved.Reason}");

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Employee ada = await read.Employees.AsNoTracking().FirstAsync(row => row.Id == _adaId);

        Assert.Equal(fileId, ada.AvatarFileId);
    }

    [SkippableFact]
    public async Task RejectingAPhotoRequestLeavesTheOldPhotoAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider)
            .RaiseAsync(PhotoRequest(await PhotoAsync(_adaId)));

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider).RejectAsync(
            raised.Request!.Id, "Please use a photo of your face.", Viewer.Everything)).Succeeded);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Employee ada = await read.Employees.AsNoTracking().FirstAsync(row => row.Id == _adaId);

        Assert.Null(ada.AvatarFileId);
    }

    // The check that matters. Every screen that shows a photo mints a signed link from
    // whatever id is on the record, so a request naming a colleague's file — or a
    // contract — would be a link to it, issued under the requester's own name.
    [SkippableFact]
    public async Task APhotoRequestCannotNameAColleaguesFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider)
            .RaiseAsync(PhotoRequest(await PhotoAsync(_benId)));

        Assert.False(raised.Succeeded);
        Assert.Equal(ChangeRequestOutcome.UnknownFile, raised.Outcome);
    }

    [SkippableFact]
    public async Task APhotoRequestCannotNameSomethingThatIsNotAPhoto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        Guid contract = await StoredAsync(
            Motee.Domain.Files.FilePurpose.EmployeeDocument,
            "contract.pdf",
            "application/pdf",
            _adaId);

        ChangeRequestResult raised = await Service(provider).RaiseAsync(PhotoRequest(contract));

        Assert.False(raised.Succeeded);
        Assert.Equal(ChangeRequestOutcome.UnknownFile, raised.Outcome);
    }

    [SkippableFact]
    public async Task APhotoRequestNamingNoFileAtAllIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider)
            .RaiseAsync(PhotoRequest(Guid.NewGuid()));

        Assert.False(raised.Succeeded);
        Assert.Equal(ChangeRequestOutcome.UnknownFile, raised.Outcome);
    }

    // Not a guid at all. The catalogue parses the value rather than trusting it, so a
    // client sending the data URL it used to send is refused instead of writing a
    // 400-character string into a uuid column.
    [SkippableFact]
    public async Task APhotoRequestCarryingSomethingOtherThanAFileIdIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseAsync(new RaiseChangeRequest
        {
            Field = "photoUrl",
            RequestedValue = "data:image/png;base64,iVBORw0KGgo=",
            Reason = "New photo.",
        });

        Assert.False(raised.Succeeded);
        Assert.Equal(ChangeRequestOutcome.UnknownFile, raised.Outcome);
    }

    // Taking a photo down is a change like putting one up, and goes through the same
    // approval. An empty value clears it.
    [SkippableFact]
    public async Task AnEmployeeCanAskForTheirPhotoToBeTakenDown()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await PhotoAsync(_adaId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee ada = await seed.Employees.FirstAsync(row => row.Id == _adaId);
            ada.AvatarFileId = fileId;
            await seed.SaveChangesAsync();
        }

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseAsync(new RaiseChangeRequest
        {
            Field = "photoUrl",
            RequestedValue = null,
            Reason = "I would rather not have a photo on the directory.",
        });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        // And the request says what was there, so HR can see what it is replacing.
        Assert.Equal(fileId.ToString(), raised.Request!.CurrentValue);

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request.Id, Viewer.Everything)).Succeeded);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Employee after = await read.Employees.AsNoTracking().FirstAsync(row => row.Id == _adaId);

        Assert.Null(after.AvatarFileId);
    }

    [SkippableFact]
    public async Task AskingForThePhotoAlreadyOnTheRecordIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await PhotoAsync(_adaId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee ada = await seed.Employees.FirstAsync(row => row.Id == _adaId);
            ada.AvatarFileId = fileId;
            await seed.SaveChangesAsync();
        }

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseAsync(PhotoRequest(fileId));

        Assert.False(raised.Succeeded);
        Assert.Equal(ChangeRequestOutcome.NoChange, raised.Outcome);
    }

    [SkippableFact]
    public async Task OnlyOnePhotoRequestCanBePendingAtATime()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        Assert.True((await Service(provider)
            .RaiseAsync(PhotoRequest(await PhotoAsync(_adaId)))).Succeeded);

        ChangeRequestResult second = await Service(provider)
            .RaiseAsync(PhotoRequest(await PhotoAsync(_adaId)));

        Assert.False(second.Succeeded);
        Assert.Equal(ChangeRequestOutcome.AlreadyPending, second.Outcome);
    }

    // A file withdrawn between the request and the decision. The approval re-checks
    // rather than trusting what the raise accepted, so it refuses instead of writing an
    // id that resolves to nothing — which on the directory is a person with no picture
    // and no explanation.
    [SkippableFact]
    public async Task APhotoThatHasGoneByApprovalTimeIsRefusedRatherThanWritten()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        Guid fileId = await PhotoAsync(_adaId);

        ChangeRequestResult raised = await Service(provider).RaiseAsync(PhotoRequest(fileId));

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        await using (MoteeDbContext gone = fixture.CreateContext(_tenantId))
        {
            await gone.StoredFiles.Where(file => file.Id == fileId).ExecuteDeleteAsync();
        }

        ActAs(provider, _hrUserId);

        ChangeRequestResult approved = await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything);

        Assert.False(approved.Succeeded);
        Assert.Equal(ChangeRequestOutcome.UnknownFile, approved.Outcome);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Employee ada = await read.Employees.AsNoTracking().FirstAsync(row => row.Id == _adaId);

        Assert.Null(ada.AvatarFileId);

        // Still pending, like any other value the approval refused: something to go back
        // to the employee about rather than a decision.
        EmployeeChangeRequest row = await read.EmployeeChangeRequests
            .AsNoTracking()
            .FirstAsync(candidate => candidate.Id == raised.Request.Id);

        Assert.Equal(ChangeRequestStatus.Pending, row.Status);
    }

    private static RaiseChangeRequest PhotoRequest(Guid fileId) => new()
    {
        Field = "photoUrl",
        RequestedValue = fileId.ToString(),
        Reason = "My photo is out of date.",
    };

    private Task<Guid> PhotoAsync(Guid employeeId) =>
        StoredAsync(
            Motee.Domain.Files.FilePurpose.EmployeeAvatar, "photo.png", "image/png", employeeId);

    private async Task<Guid> StoredAsync(
        Motee.Domain.Files.FilePurpose purpose,
        string name,
        string contentType,
        Guid ownerId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid fileId = Guid.NewGuid();

        seed.StoredFiles.Add(new Motee.Domain.Files.StoredFile
        {
            Id = fileId,
            TenantId = _tenantId,
            Purpose = purpose,
            OwnerId = ownerId,
            FileName = name,
            ContentType = contentType,
            SizeBytes = 4096,
            StorageKey = $"people/{_tenantId}/{fileId}.png",
            UploadedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();

        return fileId;
    }

    // ── raising ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ARequestRecordsWhatWasAskedAndWhatWasThere()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ChangeRequestResult raised = await Service(provider).RaiseAsync(
            Asking("phone", "08099999999", "New number."));

        Assert.True(raised.Succeeded, $"{raised.Outcome} / {raised.Reason}");

        ChangeRequestDto request = raised.Request!;

        Assert.Equal(_adaId, request.EmployeeId);
        Assert.Equal("phone", request.Field);
        Assert.Equal("Phone number", request.Label);
        Assert.Equal("08099999999", request.RequestedValue);

        // The snapshot: what Ada was looking at when she said it was wrong.
        Assert.Equal("08012345678", request.CurrentValue);
        Assert.Equal(ChangeRequestStatus.Pending, request.Status);
        Assert.Equal("Ada Adeyemi", request.EmployeeName);
    }

    // The mass-assignment case. The screen names fields as dot-paths, so the obvious
    // implementation reflects the path onto the entity — and then a request for
    // "status" approves somebody off probation.
    [SkippableTheory]
    [InlineData("status")]
    [InlineData("managerId")]
    [InlineData("departmentId")]
    [InlineData("startDate")]
    [InlineData("email")]
    [InlineData("salary")]
    public async Task AFieldOutsideTheCatalogueIsRefused(string field)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ChangeRequestResult refused = await Service(provider).RaiseAsync(
            Asking(field, "Active", "Please."));

        Assert.Equal(ChangeRequestOutcome.FieldNotRequestable, refused.Outcome);
    }

    [SkippableFact]
    public async Task ARequestForTheValueAlreadyThereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ChangeRequestResult refused = await Service(provider).RaiseAsync(
            Asking("phone", "08012345678", "No change at all."));

        // Otherwise the queue fills with requests whose approval changes nothing, and
        // HR has to open each one to find that out.
        Assert.Equal(ChangeRequestOutcome.NoChange, refused.Outcome);
    }

    [SkippableFact]
    public async Task ASecondRequestOnTheSameFieldIsRefusedWhileOneIsPending()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Service(provider).RaiseAsync(Asking())).Succeeded);

        ChangeRequestResult second = await Service(provider).RaiseAsync(
            Asking(value: "Ada-Marie"));

        // Two would leave the queue with the same decision to make twice, and whichever
        // was approved second would silently overwrite the first.
        Assert.Equal(ChangeRequestOutcome.AlreadyPending, second.Outcome);
    }

    [SkippableFact]
    public async Task ARequestWithNoReasonIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ChangeRequestOutcome.ReasonRequired,
            (await Service(provider).RaiseAsync(Asking(reason: "   "))).Outcome);
    }

    // The account owner has no employee record and never will — they run the company's
    // account rather than working there, so they have no details to change.
    [SkippableFact]
    public async Task AnAccountWithNoEmployeeRecordCannotRaiseOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _hrUserId);

        Assert.Equal(
            ChangeRequestOutcome.NoEmployeeRecord,
            (await Service(provider).RaiseAsync(Asking())).Outcome);
    }

    // ── approving writes the record ─────────────────────────────────────────

    [SkippableFact]
    public async Task ApprovingWritesTheFieldToTheEmployee()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        ActAs(provider, _hrUserId);

        ChangeRequestResult approved = await Service(provider).ApproveAsync(id, Viewer.Everything, "Confirmed.");

        Assert.True(approved.Succeeded, $"{approved.Outcome} / {approved.Reason}");
        Assert.Equal(ChangeRequestStatus.Approved, approved.Request!.Status);
        Assert.Equal("Owner Okafor", approved.Request.DecidedByName);

        // The point of the whole feature. What this replaced recorded the decision and
        // left the record untouched.
        Assert.Equal("Addie", (await AdaAsync()).PreferredName);
    }

    [SkippableFact]
    public async Task ApprovingWritesAFieldOnAProfileBlock()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(
            Asking("accountNumber", "0123456789", "Changed banks."))).Request!.Id;

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider).ApproveAsync(id, Viewer.Everything)).Succeeded);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        EmployeeBankDetails bank = await read.EmployeeBankDetails
            .AsNoTracking()
            .FirstAsync(row => row.EmployeeId == _adaId);

        // The leading zero survives, which is why these are stored as text.
        Assert.Equal("0123456789", bank.AccountNumber);
    }

    [SkippableFact]
    public async Task RejectingLeavesTheRecordAloneAndKeepsTheReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        ActAs(provider, _hrUserId);

        ChangeRequestResult rejected = await Service(provider)
            .RejectAsync(id, "Send a deed poll first.", Viewer.Everything);

        Assert.True(rejected.Succeeded, $"{rejected.Outcome} / {rejected.Reason}");
        Assert.Equal(ChangeRequestStatus.Rejected, rejected.Request!.Status);
        Assert.Equal("Send a deed poll first.", rejected.Request.DecisionNote);

        Assert.Null((await AdaAsync()).PreferredName);
    }

    // Being told no without being told why sends somebody to HR to ask, which is the
    // cost the field exists to avoid.
    [SkippableFact]
    public async Task RejectingWithoutAReasonIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        ActAs(provider, _hrUserId);

        Assert.Equal(
            ChangeRequestOutcome.NoteRequired,
            (await Service(provider).RejectAsync(id, "  ", Viewer.Everything)).Outcome);
    }

    [SkippableFact]
    public async Task DecidingTwiceIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider).ApproveAsync(id, Viewer.Everything)).Succeeded);

        // A second decision would record two people ruling on one thing.
        Assert.Equal(
            ChangeRequestOutcome.AlreadyDecided,
            (await Service(provider).RejectAsync(id, "Changed my mind.", Viewer.Everything)).Outcome);
    }

    // A value that cannot go in the column is caught at approval, which is the moment
    // it would otherwise reach the record — and the request stays pending, because a
    // refused value is something to go back to the employee about.
    [SkippableFact]
    public async Task ApprovingAValueTheRecordRefusesLeavesItPending()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(
            Asking("dateOfBirth", "2099-01-01", "Fixing my birthday."))).Request!.Id;

        ActAs(provider, _hrUserId);

        ChangeRequestResult refused = await Service(provider).ApproveAsync(id, Viewer.Everything);

        Assert.Equal(ChangeRequestOutcome.ValueRefused, refused.Outcome);

        // The sentence, not the category: whoever has to fix it needs to know what was
        // wrong with the value.
        Assert.Equal("Date of birth cannot be in the future.", refused.Reason);

        IReadOnlyList<ChangeRequestDto> mine = await Service(provider)
            .ForEmployeeAsync(_adaId);

        Assert.Equal(ChangeRequestStatus.Pending, Assert.Single(mine).Status);
    }

    // ── withdrawing ─────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheRequesterCanWithdrawTheirOwn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        ChangeRequestResult withdrawn = await Service(provider).WithdrawAsync(id);

        Assert.True(withdrawn.Succeeded, $"{withdrawn.Outcome} / {withdrawn.Reason}");

        // Distinct from rejected: the log should not read as though HR refused
        // something nobody ever ruled on.
        Assert.Equal(ChangeRequestStatus.Withdrawn, withdrawn.Request!.Status);
    }

    [SkippableFact]
    public async Task SomebodyElseCannotWithdrawIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        ActAs(provider, _benUserId);

        Assert.Equal(
            ChangeRequestOutcome.NotTheRequester,
            (await Service(provider).WithdrawAsync(id)).Outcome);
    }

    [SkippableFact]
    public async Task WithdrawingFreesTheFieldForAnotherRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        Assert.True((await Service(provider).WithdrawAsync(id)).Succeeded);

        // Only a pending one blocks, so a withdrawal lets somebody try again with a
        // different value.
        Assert.True((await Service(provider).RaiseAsync(Asking(value: "Ada-Marie"))).Succeeded);
    }

    // ── the queue and the log ───────────────────────────────────────────────

    [SkippableFact]
    public async Task TheQueueShowsPendingRequestsOldestFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid first = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        _clock.Advance(TimeSpan.FromHours(2));

        ActAs(provider, _benUserId);

        Guid second = (await Service(provider).RaiseAsync(
            Asking("phone", "08077777777", "New number."))).Request!.Id;

        ActAs(provider, _hrUserId);

        PagedResult<ChangeRequestDto> queue = await Service(provider)
            .ListAsync(new ChangeRequestQuery(), Viewer.Everything);

        Assert.Equal(2, queue.TotalItems);

        // A queue is worked from the end that has been waiting longest — the opposite
        // of the submissions register, which is read newest first.
        Assert.Equal(first, queue.Items[0].Id);
        Assert.Equal(second, queue.Items[1].Id);
    }

    [SkippableFact]
    public async Task ADecidedRequestLeavesTheQueueButStaysInTheLog()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Service(provider).RaiseAsync(Asking())).Request!.Id;

        ActAs(provider, _hrUserId);
        Assert.True((await Service(provider).ApproveAsync(id, Viewer.Everything)).Succeeded);

        Assert.Empty((await Service(provider).ListAsync(new ChangeRequestQuery(), Viewer.Everything)).Items);

        // "What happened to the change I asked for" is the question the log answers,
        // and the answer is usually something already decided.
        ChangeRequestDto logged = Assert.Single(
            await Service(provider).ForEmployeeAsync(_adaId));

        Assert.Equal(ChangeRequestStatus.Approved, logged.Status);
        Assert.Equal("Ada Adeyemi", logged.EmployeeName);
        Assert.Equal("ada Adeyemi", logged.RequestedByName);
    }

    [SkippableFact]
    public async Task MyLogShowsOnlyMyOwnRequests()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Service(provider).RaiseAsync(Asking())).Succeeded);

        ActAs(provider, _benUserId);

        Assert.Empty(await Service(provider).MineAsync());

        Assert.True((await Service(provider).RaiseAsync(
            Asking("phone", "08077777777", "New number."))).Succeeded);

        ChangeRequestDto only = Assert.Single(await Service(provider).MineAsync());

        Assert.Equal(_benId, only.EmployeeId);
    }

    // ── asking to work different hours ───────────────────────────────────────
    //
    // The hours somebody is held to are not a field and not a list: there is exactly one
    // set per person and it is a week of start and end times, so a request about it names
    // no row and carries a whole pattern. It rides the same queue as everything else here
    // because it is the same thing to whoever decides it — and approving writes the hours,
    // which is the only way the answer reaches attendance.

    private static IWorkScheduleService Schedules(ServiceProvider provider) =>
        Resolve<IWorkScheduleService>(provider);

    private static Dictionary<string, WorkingHoursDto> SchoolRun() =>
        new(StringComparer.Ordinal)
        {
            ["monday"] = new() { Start = new TimeOnly(7, 30), End = new TimeOnly(15, 30) },
            ["tuesday"] = new() { Start = new TimeOnly(7, 30), End = new TimeOnly(15, 30) },
            ["wednesday"] = new() { Start = new TimeOnly(7, 30), End = new TimeOnly(15, 30) },
            ["thursday"] = new() { Start = new TimeOnly(7, 30), End = new TimeOnly(15, 30) },
            ["friday"] = new() { Start = new TimeOnly(7, 30), End = new TimeOnly(15, 30) },
        };

    private static async Task<Guid> PatternAsync(ServiceProvider provider, string name)
    {
        WorkScheduleResult created = await Schedules(provider).CreateAsync(
            new WorkScheduleRequest
            {
                Name = name,
                Days = new Dictionary<string, WorkingHoursDto>(StringComparer.Ordinal)
                {
                    ["monday"] = new() { Start = new TimeOnly(14, 0), End = new TimeOnly(22, 0) },
                    ["tuesday"] = new() { Start = new TimeOnly(14, 0), End = new TimeOnly(22, 0) },
                },
                BreakMinutes = 30,
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Schedule!.Id;
    }

    [SkippableFact]
    public async Task SomebodyCanAskForHoursOfTheirOwnAndApprovingWritesThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload
                {
                    Days = SchoolRun(),
                    BreakMinutes = 30,
                    GraceMinutes = 5,
                },
                Reason = "The school run. I can start at half seven and finish earlier.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");
        Assert.Equal("Change a working pattern", raised.Request!.Label);

        // Still on the company default. A request is a request.
        Assert.True((await Schedules(provider).EffectiveForAsync(_adaId))!.IsDefault);

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request.Id, Viewer.Everything)).Succeeded);

        // And now attendance judges them by it, which is the whole point of asking.
        WorkScheduleDto effective = (await Schedules(provider).EffectiveForAsync(_adaId))!;

        Assert.Equal(_adaId, effective.OwnerEmployeeId);
        Assert.Equal(37.5m, effective.WeeklyHours);
        Assert.Equal(5, effective.GraceMinutes);
    }

    [SkippableFact]
    public async Task OrToBeMovedOntoOneOfTheCompanysPatterns()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid lateShift = await PatternAsync(provider, "Late Shift");

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload { WorkScheduleId = lateShift },
                Reason = "I would rather be on the late shift.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything)).Succeeded);

        Assert.Equal(lateShift, (await Schedules(provider).EffectiveForAsync(_adaId))!.Id);
    }

    // The list the form offers. Reachable without the attendance module, because an
    // employee choosing between shifts should not need the screen that configures them.
    [SkippableFact]
    public async Task TheChoicesAreTheCompanysActivePatterns()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid lateShift = await PatternAsync(provider, "Late Shift");

        await Schedules(provider).SaveOwnHoursAsync(
            _benId,
            new OwnHoursRequest { Days = SchoolRun(), BreakMinutes = 30 },
            Viewer.Everything);

        IReadOnlyList<WorkScheduleDto> choices = await Schedules(provider).ChoicesAsync();

        Assert.Contains(choices, schedule => schedule.Id == lateShift);
        Assert.Contains(choices, schedule => schedule.IsDefault);

        // Ben's own hours are not something Ada may ask to be put on.
        Assert.DoesNotContain(choices, schedule => schedule.OwnerEmployeeId is not null);
    }

    // Asking for the late shift and for half past seven on Mondays is two requests.
    // Picking one of them on their behalf is worse than telling them to ask again.
    [SkippableFact]
    public async Task AskingForBothAPatternAndTheirOwnHoursIsRefusedAtApproval()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid lateShift = await PatternAsync(provider, "Late Shift");

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload
                {
                    WorkScheduleId = lateShift,
                    Days = SchoolRun(),
                },
                Reason = "Either of these.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        ChangeRequestResult approved = await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything);

        Assert.False(approved.Succeeded);
        Assert.Equal(ChangeRequestOutcome.RecordRefused, approved.Outcome);

        // Left pending rather than marked approved, like every other refused apply:
        // there is a decision still to make.
        ActAs(provider, _adaUserId);

        Assert.Equal(
            ChangeRequestStatus.Pending,
            Assert.Single(
                await Service(provider).MineAsync(),
                row => row.Id == raised.Request.Id).Status);

        ActAs(provider, _hrUserId);

        Assert.True((await Schedules(provider).EffectiveForAsync(_adaId))!.IsDefault);
    }

    // The same rules a pattern saved by HR is held to. Hours nothing can judge a punch
    // against must not get in through an approval either.
    [SkippableFact]
    public async Task HoursThatWouldNotBeAcceptedFromHrAreNotAcceptedHere()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload
                {
                    Days = SchoolRun(),

                    // Longer than the shift it is taken from.
                    BreakMinutes = 600,
                },
                Reason = "A long lunch.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        Assert.Equal(
            ChangeRequestOutcome.RecordRefused,
            (await Service(provider).ApproveAsync(raised.Request!.Id, Viewer.Everything)).Outcome);

        Assert.True((await Schedules(provider).EffectiveForAsync(_adaId))!.IsDefault);
    }

    [SkippableFact]
    public async Task AskingForAPatternThatDoesNotExistIsRefusedAtApproval()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload { WorkScheduleId = Guid.NewGuid() },
                Reason = "That one.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        Assert.Equal(
            ChangeRequestOutcome.RecordRefused,
            (await Service(provider).ApproveAsync(raised.Request!.Id, Viewer.Everything)).Outcome);
    }

    // Nobody may ask to be put on somebody else's hours, whatever id they type. Those
    // hours belong to one person, and a second person on them would be held to a pattern
    // that changes whenever the first one's does.
    [SkippableFact]
    public async Task NorForSomebodyElsesOwnHours()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid bensHours = (await Schedules(provider).SaveOwnHoursAsync(
            _benId,
            new OwnHoursRequest { Days = SchoolRun(), BreakMinutes = 30 },
            Viewer.Everything)).Schedule!.Id;

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload { WorkScheduleId = bensHours },
                Reason = "The same as Ben.",
            });

        Assert.True(raised.Succeeded, $"{raised.Outcome} {raised.Reason}");

        ActAs(provider, _hrUserId);

        Assert.Equal(
            ChangeRequestOutcome.RecordRefused,
            (await Service(provider).ApproveAsync(raised.Request!.Id, Viewer.Everything)).Outcome);

        Assert.True((await Schedules(provider).EffectiveForAsync(_adaId))!.IsDefault);

        // And Ben still has his.
        Assert.Equal(bensHours, (await Schedules(provider).EffectiveForAsync(_benId))!.Id);
    }

    // One open request per row, which for a work pattern means one per person: there is
    // one set of hours, so a second request is the same decision twice and the second
    // approval would quietly undo the first.
    [SkippableFact]
    public async Task OnlyOneRequestAboutTheirHoursMayBeOpenAtATime()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        RaiseRecordChangeRequest asking = new()
        {
            Kind = ProfileRecordKind.WorkPattern,
            Action = ProfileRecordAction.Change,
            Record = new ProfileRecordPayload { Days = SchoolRun(), BreakMinutes = 30 },
            Reason = "The school run.",
        };

        Assert.True((await Service(provider).RaiseRecordAsync(asking)).Succeeded);

        Assert.Equal(
            ChangeRequestOutcome.AlreadyPending,
            (await Service(provider).RaiseRecordAsync(asking)).Outcome);

        // Ben asking is not Ada asking twice.
        ActAs(provider, _benUserId);

        Assert.True((await Service(provider).RaiseRecordAsync(asking)).Succeeded);
    }

    // A work pattern is always a change, never an addition or a removal. Nobody starts
    // with no hours, and nobody may ask to have none — clearing them is HR putting
    // somebody back on a shared pattern, which is not this.
    [SkippableTheory]
    [InlineData(ProfileRecordAction.Add)]
    [InlineData(ProfileRecordAction.Remove)]
    public async Task NobodyMayAskToHaveNoHoursAtAll(ProfileRecordAction action)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        Assert.Equal(
            ChangeRequestOutcome.RecordRefused,
            (await Service(provider).RaiseRecordAsync(new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = action,
                Record = new ProfileRecordPayload { Days = SchoolRun() },
                Reason = "No hours for me.",
            })).Outcome);
    }

    // Rejecting leaves the hours alone. Obvious, and worth pinning: the apply and the
    // decision are one write, so a bug that applied on the way past would be invisible.
    [SkippableFact]
    public async Task RejectingLeavesTheirHoursAsTheyWere()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, _adaUserId);

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload { Days = SchoolRun(), BreakMinutes = 30 },
                Reason = "The school run.",
            });

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider).RejectAsync(
            raised.Request!.Id, "Not while we are short on the early shift.", Viewer.Everything))
            .Succeeded);

        Assert.True((await Schedules(provider).EffectiveForAsync(_adaId))!.IsDefault);
        Assert.Null(await Schedules(provider).OwnHoursAsync(_adaId, Viewer.Everything));
    }

    // Somebody already on their own hours asking for different ones. The rewrite, not a
    // second set: the one-per-person rule would refuse the second, and the employee would
    // be told their approved request failed for a reason nobody could explain.
    [SkippableFact]
    public async Task AskingAgainLaterRewritesTheHoursTheyAlreadyHave()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid first = (await Schedules(provider).SaveOwnHoursAsync(
            _adaId,
            new OwnHoursRequest { Days = SchoolRun(), BreakMinutes = 30 },
            Viewer.Everything)).Schedule!.Id;

        ActAs(provider, _adaUserId);

        Dictionary<string, WorkingHoursDto> shorter = SchoolRun();
        shorter.Remove("friday");

        ChangeRequestResult raised = await Service(provider).RaiseRecordAsync(
            new RaiseRecordChangeRequest
            {
                Kind = ProfileRecordKind.WorkPattern,
                Action = ProfileRecordAction.Change,
                Record = new ProfileRecordPayload { Days = shorter, BreakMinutes = 30 },
                Reason = "Dropping Fridays.",
            });

        ActAs(provider, _hrUserId);

        Assert.True((await Service(provider)
            .ApproveAsync(raised.Request!.Id, Viewer.Everything)).Succeeded);

        WorkScheduleDto effective = (await Schedules(provider).EffectiveForAsync(_adaId))!;

        Assert.Equal(first, effective.Id);
        Assert.Equal(30m, effective.WeeklyHours);
    }
}
