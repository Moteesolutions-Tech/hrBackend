using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Dashboard;
using Motee.Application.Employees;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Application.Tenancy;
using Motee.Domain.Approvals;
using Motee.Domain.Audit;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The owner's account exists before any employee does, and now stays that way.
//
// Creating an employee record with their address used to attach it to their login, which
// was how the founder acquired one. They no longer may: an owner runs the account rather
// than working there, so they are not in the directory, take no leave and sit in nobody's
// reporting line. The linking mechanism survives for ordinary accounts; it skips owners.
[Collection(PostgresCollection.Name)]
public class OnboardingGapsTests(PostgresFixture fixture)
{
    private const string AdminEmail = "admin@acme.com";

    private async Task<(Guid TenantId, Guid UserId, ServiceProvider Provider)> RegisterAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = AdminEmail,
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = registration.TenantId;

        return (registration.TenantId, registration.UserId, provider);
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static async Task<Guid> DepartmentAsync(ServiceProvider provider) =>
        (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
        .Department!.Id;

    private static EmployeeRequest Employee(Guid departmentId, string email, string firstName = "Ada") => new()
    {
        FirstName = firstName,
        LastName = "Okafor",
        Email = email,
        Phone = "08012345678",
        JobTitle = "Head of People",
        DepartmentId = departmentId,
        EmploymentType = EmploymentType.FullTime,
    };

    // A new tenant starts with exactly one department, and this used to assert it
    // started with none.
    //
    // "Nothing is invented for a new tenant" was the rule, and a department is the one
    // place it had to give: EmployeeRequest.DepartmentId is required and validated, so a
    // company with no departments could not add its first employee — which is the first
    // thing anybody does after signing up. The web app team reported it as a hard break
    // and they were right.
    //
    // One neutral department rather than a taxonomy, so the company renames it instead of
    // deleting four it never wanted. Everything else on this screen is still uninvented.
    [SkippableFact]
    public async Task ANewTenantStartsWithOneDepartmentToHireInto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, _, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        await Resolve<ITenantSetupService>(owned).CompleteAsync(tenantId);

        DepartmentDto department = Assert.Single(
            await Resolve<IDepartmentService>(owned).ListAsync());

        Assert.Equal("General", department.Name);

        // Still nobody's department to head. A company of one has no department head.
        Assert.Null(department.HeadEmployeeId);
    }

    [SkippableFact]
    public async Task AddingAnEmployeeBeforeAnyDepartmentIsRefusedClearly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        EmployeeResult result = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(Guid.NewGuid(), "bola@acme.com"));

        Assert.Equal(EmployeeOutcome.UnknownDepartment, result.Outcome);
    }

    // The inverse of what this file used to assert. Somebody may still want a directory
    // row for the person who signed up — they are a real person at a real company — but
    // it is a separate thing from their login, and the two no longer meet.
    [SkippableFact]
    public async Task CreatingARecordWithTheOwnersAddressDoesNotLinkTheirAccount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid userId, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);

        EmployeeResult created = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, AdminEmail));

        // The record is created — somebody may genuinely want a row for that person —
        // but the owner's login does not become it.
        Assert.True(created.Succeeded, created.Outcome.ToString());

        await using MoteeDbContext context = fixture.CreateContext(tenantId);

        Assert.Null((await context.TenantMemberships
            .SingleAsync(candidate => candidate.UserId == userId)).EmployeeId);
    }

    // The owner reaches everything through the bypass, so Self scope is moot for them —
    // but the employee-shaped surfaces are genuinely empty, and that is correct rather
    // than a missing record. Pinned so nobody "fixes" it by linking them again.
    [SkippableFact]
    public async Task TheOwnerHasNoEmployeeRecordToActAs()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);

        await Resolve<IEmployeeService>(owned).CreateAsync(Employee(departmentId, AdminEmail));

        Assert.Null(await Resolve<ICurrentEmployee>(owned).IdAsync());
    }


    [SkippableFact]
    public async Task AnUnrelatedEmployeeDoesNotLinkToTheOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid userId, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);

        await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, "bola@acme.com", "Bola"));

        await using MoteeDbContext context = fixture.CreateContext(tenantId);

        Assert.Null((await context.TenantMemberships
            .SingleAsync(candidate => candidate.UserId == userId)).EmployeeId);
    }


    [SkippableFact]
    public async Task AnOrdinaryAccountStillLinks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, _, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = "Bola",
                LastName = "Okafor",
                Email = "bola@acme.com",
                NormalizedEmail = "BOLA@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = tenantId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        EmployeeResult created = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, "bola@acme.com", "Bola"));

        await using MoteeDbContext context = fixture.CreateContext(tenantId);

        // The link lands on the membership, not the account: which employee record an
        // account answers to is a per-company fact now.
        Assert.Equal(
            created.Employee!.Id,
            (await context.TenantMemberships
                .SingleAsync(candidate => candidate.UserId == userId)).EmployeeId);
    }

    // Day one, the whole way through: the owner invites the first person, that person
    // hands in their pack, and somebody has to review it. The joiner has no manager and
    // their department has no head, which is what every new customer meets.
    //
    // This used to end with no review at all — the chain could not start, and a record
    // with no chain counted as approved, so the result was indistinguishable from one
    // HR typed in themselves and nobody ever looked at the pack. The test asserted that
    // on purpose and said it was not the behaviour we wanted.
    //
    // It now ends with the owner holding it. The owner already stands in for an access
    // level nobody holds; standing in as the line manager nobody has is the same
    // promise, and a company's first joiner is exactly when it is needed.
    [SkippableFact]
    public async Task TheFirstInvitedJoinersPackWaitsOnTheOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid ownerUserId, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);

        // The seeded chain, not one the test wrote: LineManager required, department
        // head optional. Substituting a friendlier chain here would be testing the
        // substitute.
        EmployeeResult hired = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, "bola@acme.com", "Bola"), OnboardingMethod.Invite);

        Assert.True(hired.Succeeded, hired.Outcome.ToString());

        IOnboardingService onboarding = Resolve<IOnboardingService>(owned);

        OnboardingResult submitted = await onboarding.SubmitAsync(hired.Employee!.Id);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());

        // A real chain, waiting on a named person rather than on nobody.
        Assert.NotNull(submitted.Record!.Review);
        Assert.Null(submitted.Record.ReviewUnavailableReason);

        ApprovalStepDto waiting = submitted.Record.Review!.CurrentStep!;

        Assert.Equal("Line manager approval", waiting.Label);
        Assert.Equal("Ada Okafor", waiting.ResolvedName);

        // The owner has no employee record, which is the whole reason they could not
        // stand in before — the step holds their account instead.
        Assert.Equal(ownerUserId, waiting.ResolvedUserId);
        Assert.Null(waiting.ResolvedEmployeeId);
        Assert.Null(waiting.ResolvedRoleId);

        // And it does not read as stuck. Everything downstream asked "is there an
        // employee or a role behind this step", so a step held by an account looked
        // identical to one held by nobody.
        Assert.False(submitted.Record.Review.IsBlocked);
        Assert.Null(submitted.Record.Review.BlockedReason);
    }

    // The Action Centre's reading of the same step. "Approval waiting on nobody" is a
    // Critical item meant for chains that cannot move at all; a pack sitting with the
    // owner moves the moment they open it, and every new company would have had one.
    [SkippableFact]
    public async Task ThePackWaitingOnTheOwnerIsNotReportedAsStuck()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid ownerUserId, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Resolve<PostgresFixture.StubRequestContext>(owned).UserId = ownerUserId.ToString();

        Guid departmentId = await DepartmentAsync(owned);

        EmployeeResult hired = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, "bola@acme.com", "Bola"), OnboardingMethod.Invite);

        Assert.True(hired.Succeeded, hired.Outcome.ToString());
        Assert.True((await Resolve<IOnboardingService>(owned)
            .SubmitAsync(hired.Employee!.Id)).Succeeded);

        HrActionsDashboardDto actions = await Resolve<IDashboardService>(owned)
            .HrActionsAsync(CancellationToken.None);

        Assert.DoesNotContain(
            actions.Categories.SelectMany(category => category.Actions),
            action => action.Id.StartsWith("approval-stuck:", StringComparison.Ordinal));
    }

    // And it is a real review, not a formality: until the owner decides, the record is
    // not complete. This is the half that stops "nobody looked" passing as "approved".
    [SkippableFact]
    public async Task ThatPackIsNotCompleteUntilTheOwnerApprovesIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid ownerUserId, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);

        EmployeeResult hired = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, "bola@acme.com", "Bola"), OnboardingMethod.Invite);

        IOnboardingService onboarding = Resolve<IOnboardingService>(owned);

        OnboardingResult submitted = await onboarding.SubmitAsync(hired.Employee!.Id);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());

        Guid recordId = (await onboarding.EnsureAsync(hired.Employee!.Id)).Id;

        Assert.Equal(
            OnboardingOutcome.ReviewIncomplete,
            (await Resolve<IOnboardingService>(owned).CompleteAsync(recordId)).Outcome);

        // The owner decides it, as the person the step resolved to.
        Resolve<PostgresFixture.StubRequestContext>(owned).UserId = ownerUserId.ToString();

        ApprovalResult decided = await Resolve<IApprovalService>(owned).DecideAsync(
            submitted.Record!.Review!.Id, ApprovalStepStatus.Approved, "Checked.");

        Assert.True(decided.Succeeded, decided.Outcome.ToString());

        // The review is no longer what is in its way. It is not finished either: this
        // company's seeded onboarding checklist is still open, and under the three gates
        // required work holds a record open as firmly as an unread pack does. What the
        // owner's decision changed is which gate refuses.
        Assert.Equal(
            OnboardingOutcome.TasksIncomplete,
            (await Resolve<IOnboardingService>(owned).CompleteAsync(recordId)).Outcome);
    }

    // The last way a submitted pack used to reach Completed with nobody having read it:
    // the company has no onboarding route at all, so there was no chain to start.
    //
    // It completed anyway, with an audit entry admitting nobody had reviewed it. Under
    // the three gates it does not: an unread pack is not an approved one, and letting it
    // through on the company's own misconfiguration signed records off in HR's name that
    // HR had never seen. The way out is closing the record early with a stated reason,
    // which is a decision somebody makes and is recorded as theirs — see
    // OnboardingGatesTests.ClosingEarlyFinishesItAndSaysWhy.
    //
    // The joiner is not left waiting on a setting they cannot see: the reason nobody can
    // review their pack is on the record, in front of HR, from the moment it is handed in.
    [SkippableFact]
    public async Task APackWithNoRouteToReviewItIsNotSignedOffQuietly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, _, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);

        // Somebody deactivated the onboarding chain. Nothing else about the company
        // is unusual.
        await using (MoteeDbContext seed = fixture.CreateContext(tenantId))
        {
            await seed.ApprovalTemplates
                .Where(template => template.DocumentType == ApprovalDocumentTypes.Onboarding)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    template => template.IsActive,
                    false));
        }

        EmployeeResult hired = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, "bola@acme.com", "Bola"), OnboardingMethod.Invite);

        IOnboardingService onboarding = Resolve<IOnboardingService>(owned);

        // Handing the pack in reports that nobody can review it — and keeps it. The
        // joiner has done their part; the gap is the company's.
        Assert.Equal(
            OnboardingOutcome.ReviewUnstartable,
            (await onboarding.SubmitAsync(hired.Employee!.Id)).Outcome);

        OnboardingRecord record = await onboarding.EnsureAsync(hired.Employee!.Id);

        // Submitted by the joiner, and no chain behind it: the shape this is about.
        Assert.Equal(OnboardingSubmission.Submitted, record.Submission);
        Assert.Null(record.ApprovalInstanceId);
        Assert.NotNull(record.ReviewUnavailableReason);

        Guid recordId = record.Id;

        Assert.Equal(
            OnboardingOutcome.ReviewIncomplete,
            (await Resolve<IOnboardingService>(owned).CompleteAsync(recordId)).Outcome);

        await using MoteeDbContext trail = fixture.CreateContext(tenantId);

        Assert.Equal(
            OnboardingStage.PreBoarding,
            (await trail.OnboardingRecords.AsNoTracking()
                .SingleAsync(row => row.Id == recordId)).Stage);

        // And nothing in the trail says it was signed off, because nothing signed it off.
        // Approve is what an auditor filters for and what closing early writes; the
        // interceptor's own Create/Update rows for the same record are not that.
        Assert.False(
            await trail.AuditEntries
                .AsNoTracking()
                .AnyAsync(row => row.EntityId == recordId && row.Action == AuditAction.Approve));
    }

    // The other half: a record HR typed in themselves wants no review and must not be
    // marked as missing one. Both come back with a null Review, so this is the only
    // thing separating "nothing to do" from "nobody looked".
    [SkippableFact]
    public async Task ARecordThatNeverNeededAReviewCarriesNoReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);

        EmployeeResult hired = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, "bola@acme.com", "Bola"), OnboardingMethod.Manual);

        OnboardingResult submitted = await Resolve<IOnboardingService>(owned)
            .SubmitAsync(hired.Employee!.Id);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());
        Assert.Null(submitted.Record!.Review);
        Assert.Null(submitted.Record.ReviewUnavailableReason);
    }

    // One address, one employee. Untouched by the owner rule: the refusal comes from the
    // employee table, not from who is linked to what.
    [SkippableFact]
    public async Task ASecondRecordForTheSameAddressIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await RegisterAsync();
        await using ServiceProvider owned = provider;

        Guid departmentId = await DepartmentAsync(owned);

        await Resolve<IEmployeeService>(owned).CreateAsync(Employee(departmentId, AdminEmail));

        EmployeeResult second = await Resolve<IEmployeeService>(owned)
            .CreateAsync(Employee(departmentId, AdminEmail, "Someone"));

        Assert.Equal(EmployeeOutcome.DuplicateEmail, second.Outcome);
    }
}
