using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// A role step is a queue, not a person, and that difference is the whole of phase 2.
// Everyone holding the level can see it; the first to act decides it; and who holds it is
// read at the moment somebody tries, never frozen at submission.
[Collection(PostgresCollection.Name)]
public class ApprovalRoleStepTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _roleId;
    private Guid _subjectId;
    private Guid _firstHolderUserId;
    private Guid _secondHolderUserId;
    private Guid _outsiderUserId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _roleId = Guid.NewGuid();
        _subjectId = Guid.NewGuid();
        _firstHolderUserId = Guid.NewGuid();
        _secondHolderUserId = Guid.NewGuid();
        _outsiderUserId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.AccessLevels.Add(new AccessLevel
            {
                Id = _roleId,
                TenantId = _tenantId,
                Name = "HR Admin",
                Status = AccessLevelStatus.Active,
                Kind = AccessLevelKind.Custom,
                Scope = DataScope.Everything,
                Permissions = [],
            });

            Add(seed, _firstHolderUserId, "Ada", holdsRole: true);
            Add(seed, _secondHolderUserId, "Cara", holdsRole: true);
            Add(seed, _outsiderUserId, "Emeka", holdsRole: false);

            seed.Employees.Add(new Employee
            {
                Id = _subjectId,
                TenantId = _tenantId,
                FirstName = "Ben",
                LastName = "Adeyemi",
                Email = "ben@acme.com",
                Status = EmployeeStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    private void Add(MoteeDbContext seed, Guid userId, string first, bool holdsRole)
    {
        Guid employeeId = Guid.NewGuid();

        seed.Employees.Add(new Employee
        {
            Id = employeeId,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Status = EmployeeStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            NormalizedEmail = $"{first.ToUpperInvariant()}@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        // Ties the account to the company. OwnerAsync below does the same for the owner;
        // this is the other way a user gets created in this file.
        seed.TenantMemberships.Add(new Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            IsOwner = false,
            Status = Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        if (holdsRole)
        {
            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = userId,
                AccessLevelId = _roleId,
                AssignedAt = DateTimeOffset.UtcNow,
            });
        }
    }

    private async Task<Guid> TemplateAsync(
        ServiceProvider provider,
        Guid? roleId = null,
        bool required = true)
    {
        ApprovalTemplateResult created = await Templates(provider).CreateAsync(
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = "Leave approval",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "HR review",
                        Approver = ApproverResolver.Role,
                        RoleId = roleId ?? _roleId,
                        Required = required,
                    },
                ],
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Template!.Id;
    }

    private static IApprovalTemplateService Templates(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IApprovalTemplateService>();

    private static IApprovalService As(ServiceProvider provider, Guid userId)
    {
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

        return provider.CreateScope().ServiceProvider.GetRequiredService<IApprovalService>();
    }

    private Task<ApprovalResult> StartAsync(ServiceProvider provider, Guid actingAs) =>
        As(provider, actingAs).StartAsync(new StartApprovalRequest
        {
            DocumentType = ApprovalDocumentTypes.LeaveRequest,
            SubjectType = "LeaveRequest",
            SubjectId = Guid.NewGuid(),
            SubjectEmployeeId = _subjectId,
        });

    // The step lands on the level rather than on a person, and says so in the name a
    // screen shows — "with HR Admin", the same field that says "with Ada Okafor".
    [SkippableFact]
    public async Task ARoleStepResolvesToTheLevelRatherThanAPerson()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        Assert.True(started.Succeeded, started.Outcome.ToString());

        ApprovalStepDto step = Assert.Single(started.Approval!.Steps);

        Assert.Equal(_roleId, step.ResolvedRoleId);
        Assert.Null(step.ResolvedEmployeeId);
        Assert.Equal("HR Admin", step.ResolvedName);
    }

    // The point of a queue: it appears for everybody who could clear it, not for one
    // arbitrarily chosen holder.
    [SkippableFact]
    public async Task EveryHolderSeesItInTheirQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);
        await StartAsync(provider, _outsiderUserId);

        Assert.Single((await As(provider, _firstHolderUserId).MyQueueAsync(new PagedQuery())).Items);
        Assert.Single((await As(provider, _secondHolderUserId).MyQueueAsync(new PagedQuery())).Items);

        // And not for somebody who does not hold it, which is the half that matters.
        Assert.Empty((await As(provider, _outsiderUserId).MyQueueAsync(new PagedQuery())).Items);
    }

    [SkippableFact]
    public async Task AnyHolderCanDecideItAndTheFirstToActDecides()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);
        Guid id = started.Approval!.Id;

        ApprovalResult decided = await As(provider, _secondHolderUserId)
            .DecideAsync(id, ApprovalStepStatus.Approved);

        Assert.True(decided.Succeeded, decided.Outcome.ToString());
        Assert.Equal(ApprovalStatus.Approved, decided.Approval!.Status);

        // It leaves the other holder's queue, because it is no longer waiting on anybody.
        Assert.Empty((await As(provider, _firstHolderUserId).MyQueueAsync(new PagedQuery())).Items);
    }

    [SkippableFact]
    public async Task SomebodyWithoutTheLevelCannotDecideIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        Assert.Equal(
            ApprovalOutcome.NotTheApprover,
            (await As(provider, _outsiderUserId)
                .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Approved)).Outcome);
    }

    // The reason membership is read live rather than snapshotted. Somebody who joins the
    // team after a request was submitted must be able to clear it — otherwise a queue
    // becomes unreachable the moment the people in it change.
    [SkippableFact]
    public async Task SomebodyGivenTheLevelAfterSubmissionCanStillAct()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = _outsiderUserId,
                AccessLevelId = _roleId,
                AssignedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        Assert.Single((await As(provider, _outsiderUserId).MyQueueAsync(new PagedQuery())).Items);

        Assert.True((await As(provider, _outsiderUserId)
            .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Approved)).Succeeded);
    }

    // The other direction: losing the level takes the work away too, so a queue cannot be
    // cleared by somebody who has been moved off it.
    [SkippableFact]
    public async Task SomebodyWhoLosesTheLevelCanNoLongerAct()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.UserAccessLevels.RemoveRange(
                seed.UserAccessLevels.Where(assignment => assignment.UserId == _firstHolderUserId));

            await seed.SaveChangesAsync();
        }

        Assert.Empty((await As(provider, _firstHolderUserId).MyQueueAsync(new PagedQuery())).Items);

        Assert.Equal(
            ApprovalOutcome.NotTheApprover,
            (await As(provider, _firstHolderUserId)
                .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Approved)).Outcome);
    }

    // A deactivated level grants nothing to anyone still holding it — that is what
    // deactivating means everywhere else, and a chain that ignored it would be a way
    // round it.
    [SkippableFact]
    public async Task ADeactivatedLevelResolvesToNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            AccessLevel level = await seed.AccessLevels.FirstAsync(item => item.Id == _roleId);
            level.Status = AccessLevelStatus.Inactive;

            await seed.SaveChangesAsync();
        }

        // The step was required, so the chain cannot start rather than silently
        // approving something nobody looked at.
        Assert.Equal(ApprovalOutcome.Unstartable, (await StartAsync(provider, _outsiderUserId)).Outcome);
    }

    // Approving your own request is not an approval, whether you were named by position
    // or reached through a role.
    [SkippableFact]
    public async Task TheOnlyHolderCannotApproveTheirOwnRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        Guid soleHolderEmployeeId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            // Leave one holder, and make the request about them.
            seed.UserAccessLevels.RemoveRange(
                seed.UserAccessLevels.Where(assignment => assignment.UserId == _secondHolderUserId));

            soleHolderEmployeeId = await seed.TenantMemberships
                .Where(membership => membership.UserId == _firstHolderUserId
                    && membership.TenantId == _tenantId)
                .Select(membership => membership.EmployeeId!.Value)
                .FirstAsync();

            await seed.SaveChangesAsync();
        }

        ApprovalResult started = await As(provider, _firstHolderUserId).StartAsync(
            new StartApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                SubjectType = "LeaveRequest",
                SubjectId = Guid.NewGuid(),
                SubjectEmployeeId = soleHolderEmployeeId,
            });

        Assert.Equal(ApprovalOutcome.Unstartable, started.Outcome);
    }

    // The gap the sole-holder rule above left open. Excluding the requester only when
    // they are the only holder meant that with two holders the step went to the level's
    // queue — and the queue included them, so the subject of the request could clear it
    // themselves. A second holder does not make self-approval a second pair of eyes.
    [SkippableFact]
    public async Task AHolderCannotApproveTheirOwnRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        ApprovalResult started = await AboutAsync(
            provider, await EmployeeOfAsync(_firstHolderUserId));

        Assert.True(started.Succeeded, started.Outcome.ToString());

        Assert.Equal(
            ApprovalOutcome.OwnRequest,
            (await As(provider, _firstHolderUserId)
                .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Approved)).Outcome);

        // The other half, and the one that says the fix is narrow: the step is still a
        // live queue for everybody else holding the level.
        Assert.True((await As(provider, _secondHolderUserId)
            .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Approved)).Succeeded);
    }

    // Refusing the decision is not enough on its own. A request sitting in somebody's
    // queue reads as theirs to act on, and the only way to clear it would be to hand it
    // to a colleague by hand — so it does not belong there in the first place.
    [SkippableFact]
    public async Task TheirOwnRequestIsNotInTheirQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        await AboutAsync(provider, await EmployeeOfAsync(_firstHolderUserId));

        Assert.Empty((await As(provider, _firstHolderUserId).MyQueueAsync(new PagedQuery())).Items);
        Assert.Single((await As(provider, _secondHolderUserId).MyQueueAsync(new PagedQuery())).Items);
    }

    // Rejecting your own request is refused for the same reason approving it is. It
    // looks harmless — nobody games a chain to turn themselves down — but the decision
    // is recorded as the level having reviewed it, and it did not.
    [SkippableFact]
    public async Task AHolderCannotRejectTheirOwnRequestEither()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await TemplateAsync(provider);

        ApprovalResult started = await AboutAsync(
            provider, await EmployeeOfAsync(_firstHolderUserId));

        Assert.Equal(
            ApprovalOutcome.OwnRequest,
            (await As(provider, _firstHolderUserId)
                .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Rejected)).Outcome);
    }

    // The employee behind an account, which the Add helper above does not hand back.
    private async Task<Guid> EmployeeOfAsync(Guid userId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        return await seed.TenantMemberships
            .Where(membership => membership.UserId == userId
                && membership.TenantId == _tenantId)
            .Select(membership => membership.EmployeeId!.Value)
            .FirstAsync();
    }

    // A request about somebody other than the default subject. Raised by an outsider, so
    // that who submitted it is never what the assertion turns on.
    private Task<ApprovalResult> AboutAsync(ServiceProvider provider, Guid subjectEmployeeId) =>
        As(provider, _outsiderUserId).StartAsync(new StartApprovalRequest
        {
            DocumentType = ApprovalDocumentTypes.LeaveRequest,
            SubjectType = "LeaveRequest",
            SubjectId = Guid.NewGuid(),
            SubjectEmployeeId = subjectEmployeeId,
        });

    // A level with nobody in it is a queue nobody will ever open. Saying so at submission
    // is the difference between a chain that stalls visibly and one that stalls silently.
    //
    // This tenant has no owner, which is why it resolves to nobody at all. A real tenant
    // always has one, and there the owner catches it — see AnEmptyLevelFallsToTheOwner.
    [SkippableFact]
    public async Task AnEmptyLevelResolvesToNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid emptyRoleId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.AccessLevels.Add(new AccessLevel
            {
                Id = emptyRoleId,
                TenantId = _tenantId,
                Name = "Finance",
                Status = AccessLevelStatus.Active,
                Kind = AccessLevelKind.Custom,
                Scope = DataScope.Everything,
                Permissions = [],
            });

            await seed.SaveChangesAsync();
        }

        await TemplateAsync(provider, emptyRoleId);

        Assert.Equal(ApprovalOutcome.Unstartable, (await StartAsync(provider, _outsiderUserId)).Outcome);
    }

    // ── the owner as the approver of last resort ────────────────────────────
    //
    // A new company holds none of its own access levels: the levels are seeded, the jobs
    // they describe are not given out until somebody is hired into them. Every seeded
    // chain routing a step to Payroll & Finance or HR Admin therefore pointed at an empty
    // queue, and the test above is what that does — the request is refused outright, so a
    // company could not file an expense claim on its first day.
    //
    // The owner catches those. Not by holding the level, which would make the registrant
    // the HR admin by construction and is the thing TenantRegistrationService deliberately
    // stopped doing — but by the bypass they already have, which exists so that a company
    // can never be locked out by how its own levels are configured. It applies only while
    // the level has nobody in it, so it disappears the day somebody is appointed.

    private async Task<Guid> OwnerAsync()
    {
        Guid ownerUserId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new ApplicationUser
        {
            Id = ownerUserId,

            // No employee record, and permanently so: ck_users_owner_is_not_an_employee
            // forbids one. The owner is an account, not a member of staff.
            FirstName = "Ngozi",
            LastName = "Balogun",
            Email = "owner@acme.com",
            NormalizedEmail = "OWNER@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        // The membership is what makes them the owner *here*. The flag on the account
        // used to be enough; it is not, because owning one company must not carry the
        // bypass into another.
        seed.TenantMemberships.Add(new Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = ownerUserId,
            TenantId = _tenantId,
            EmployeeId = null,
            IsOwner = true,
            Status = Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return ownerUserId;
    }

    private async Task<Guid> EmptyLevelAsync(string name)
    {
        Guid levelId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = name,
            Status = AccessLevelStatus.Active,
            Kind = AccessLevelKind.Custom,
            Scope = DataScope.Everything,
            Permissions = [],
        });

        await seed.SaveChangesAsync();

        return levelId;
    }

    [SkippableFact]
    public async Task AnEmptyLevelFallsToTheOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ownerUserId = await OwnerAsync();
        Guid financeId = await EmptyLevelAsync("Payroll & Finance");

        await TemplateAsync(provider, financeId);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        Assert.True(started.Succeeded, started.Outcome.ToString());
        Assert.False(started.Approval!.IsBlocked);

        // Still a role step. The owner is who may act on it, not what it asks for, so the
        // screen goes on naming the level rather than naming the owner.
        Assert.Equal(financeId, started.Approval.CurrentStep!.ResolvedRoleId);

        ApprovalResult decided = await As(provider, ownerUserId)
            .DecideAsync(started.Approval.Id, ApprovalStepStatus.Approved);

        Assert.True(decided.Succeeded, decided.Outcome.ToString());
        Assert.Equal(ApprovalStatus.Approved, decided.Approval!.Status);
    }

    // The queue, not only the decision. A fallback the owner cannot see is one they will
    // never act on, and the request would stall just as surely as before.
    [SkippableFact]
    public async Task TheFallbackShowsUpInTheOwnersQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ownerUserId = await OwnerAsync();
        Guid financeId = await EmptyLevelAsync("Payroll & Finance");

        await TemplateAsync(provider, financeId);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        Assert.True(started.Succeeded, started.Outcome.ToString());

        PagedResult<ApprovalDto> queue = await As(provider, ownerUserId)
            .MyQueueAsync(new PagedQuery());

        Assert.Equal(started.Approval!.Id, Assert.Single(queue.Items).Id);

        // And not in the queue of somebody who merely works there.
        Assert.Empty((await As(provider, _outsiderUserId).MyQueueAsync(new PagedQuery())).Items);
    }

    // The bypass is for a level nobody holds, not for every level. Once the company has
    // appointed somebody the owner is out of it — otherwise the chain would never stop
    // being approvable by the one account that answers to nobody.
    [SkippableFact]
    public async Task TheOwnerStandsDownOnceSomebodyHoldsTheLevel()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ownerUserId = await OwnerAsync();

        await TemplateAsync(provider);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        Assert.True(started.Succeeded, started.Outcome.ToString());

        // _roleId is held by Ada and Cara, so the owner has no business here.
        ApprovalResult refused = await As(provider, ownerUserId)
            .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Approved);

        Assert.Equal(ApprovalOutcome.NotTheApprover, refused.Outcome);

        Assert.Empty((await As(provider, ownerUserId).MyQueueAsync(new PagedQuery())).Items);

        // The people who do hold it are unaffected.
        Assert.True(
            (await As(provider, _firstHolderUserId)
                .DecideAsync(started.Approval.Id, ApprovalStepStatus.Approved)).Succeeded);
    }

    // Caught at save rather than left to fail at resolution, where it would present as an
    // approval mysteriously skipping a step somebody configured on purpose.
    [SkippableFact]
    public async Task ARoleStepNamingNoLevelIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ApprovalTemplateResult created = await Templates(provider).CreateAsync(
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = "Broken",
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "HR review",
                        Approver = ApproverResolver.Role,
                        Required = true,
                    },
                ],
            });

        Assert.Equal(ApprovalTemplateOutcome.RoleMissing, created.Outcome);
    }

    // Another company's access level is not a level this tenant can name. The tenant
    // filter answers this on its own — it is simply not found — but a chain that could
    // point at one would put another company's staff in this company's queue.
    [SkippableFact]
    public async Task ARoleStepCannotNameAnotherCompanysLevel()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid otherTenantId = Guid.NewGuid();
        Guid theirRoleId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = otherTenantId,
                Name = "Other",
                Slug = $"other-{otherTenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            seed.AccessLevels.Add(new AccessLevel
            {
                Id = theirRoleId,
                TenantId = otherTenantId,
                Name = "Their HR",
                Status = AccessLevelStatus.Active,
                Kind = AccessLevelKind.Custom,
                Scope = DataScope.Everything,
                Permissions = [],
            });

            await seed.SaveChangesAsync();
        }

        ApprovalTemplateResult created = await Templates(provider).CreateAsync(
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = "Cross tenant",
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "HR review",
                        Approver = ApproverResolver.Role,
                        RoleId = theirRoleId,
                        Required = true,
                    },
                ],
            });

        Assert.Equal(ApprovalTemplateOutcome.RoleMissing, created.Outcome);
    }

    // A role id left behind on a step later switched to a positional rule would sit there
    // looking authoritative and be read by nothing.
    [SkippableFact]
    public async Task SwitchingAStepAwayFromRoleDropsTheRole()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid templateId = await TemplateAsync(provider);

        ApprovalTemplateResult updated = await Templates(provider).UpdateAsync(
            templateId,
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = "Leave approval",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Line manager approval",
                        Approver = ApproverResolver.LineManager,
                        RoleId = _roleId,
                        Required = true,
                    },
                ],
            });

        Assert.True(updated.Succeeded, updated.Outcome.ToString());

        ApprovalTemplateStepDto step = Assert.Single(updated.Template!.Steps);

        Assert.Null(step.RoleId);
        Assert.Null(step.RoleName);
    }

    // The recovery path for a chain stopped against a gap in the org chart.
    //
    // Steps resolve once, at submission, so fixing the cause afterwards does not unstick
    // anything on its own — and the stuck step has no approver, so no decision path ever
    // runs against it again. Without this the only way out is cancelling and losing the
    // approvals already given.
    [SkippableFact]
    public async Task ABlockedChainCanBeAskedToLookAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid emptyRoleId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.AccessLevels.Add(new AccessLevel
            {
                Id = emptyRoleId,
                TenantId = _tenantId,
                Name = "Finance",
                Status = AccessLevelStatus.Active,
                Kind = AccessLevelKind.Custom,
                Scope = DataScope.Everything,
                Permissions = [],
            });

            await seed.SaveChangesAsync();
        }

        // Two steps: one that resolves, then one that does not. The chain starts, because
        // there is work to be getting on with, and stops at the empty level.
        ApprovalTemplateResult template = await Templates(provider).CreateAsync(
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = "Leave approval",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "HR review",
                        Approver = ApproverResolver.Role,
                        RoleId = _roleId,
                        Required = true,
                    },
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Finance review",
                        Approver = ApproverResolver.Role,
                        RoleId = emptyRoleId,
                        Required = true,
                    },
                ],
            });

        Assert.True(template.Succeeded, template.Outcome.ToString());

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);
        Assert.True(started.Succeeded, started.Outcome.ToString());

        Guid id = started.Approval!.Id;

        ApprovalResult afterFirst = await As(provider, _firstHolderUserId)
            .DecideAsync(id, ApprovalStepStatus.Approved);

        // Stopped, and saying so rather than looking like ordinary progress — otherwise
        // it ages quietly in nobody's queue.
        Assert.Equal(ApprovalStatus.InProgress, afterFirst.Approval!.Status);
        Assert.True(afterFirst.Approval.IsBlocked);
        Assert.Contains("Finance", afterFirst.Approval.BlockedReason!, StringComparison.Ordinal);

        // Somebody joins Finance.
        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = _secondHolderUserId,
                AccessLevelId = emptyRoleId,
                AssignedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ApprovalResult looked = await As(provider, _outsiderUserId).ReresolveAsync(id);

        Assert.True(looked.Succeeded, looked.Outcome.ToString());
        Assert.False(looked.Approval!.IsBlocked);

        // And it is now genuinely actionable, not merely un-flagged.
        Assert.Single((await As(provider, _secondHolderUserId).MyQueueAsync(new PagedQuery())).Items);

        Assert.True((await As(provider, _secondHolderUserId)
            .DecideAsync(id, ApprovalStepStatus.Approved)).Succeeded);
    }

    // The common case, handled without anybody having to ask: the gap is filled while an
    // earlier step is still being decided, and the chain picks it up as it moves.
    [SkippableFact]
    public async Task AGapFilledWhileAnEarlierStepIsDecidedIsPickedUpAutomatically()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid emptyRoleId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.AccessLevels.Add(new AccessLevel
            {
                Id = emptyRoleId,
                TenantId = _tenantId,
                Name = "Finance",
                Status = AccessLevelStatus.Active,
                Kind = AccessLevelKind.Custom,
                Scope = DataScope.Everything,
                Permissions = [],
            });

            await seed.SaveChangesAsync();
        }

        await Templates(provider).CreateAsync(new ApprovalTemplateRequest
        {
            DocumentType = ApprovalDocumentTypes.LeaveRequest,
            Name = "Leave approval",
            IsDefault = true,
            Steps =
            [
                new ApprovalTemplateStepRequest
                {
                    Label = "HR review",
                    Approver = ApproverResolver.Role,
                    RoleId = _roleId,
                    Required = true,
                },
                new ApprovalTemplateStepRequest
                {
                    Label = "Finance review",
                    Approver = ApproverResolver.Role,
                    RoleId = emptyRoleId,
                    Required = true,
                },
            ],
        });

        Guid id = (await StartAsync(provider, _outsiderUserId)).Approval!.Id;

        // Filled before the first approver gets round to deciding.
        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = _secondHolderUserId,
                AccessLevelId = emptyRoleId,
                AssignedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ApprovalResult afterFirst = await As(provider, _firstHolderUserId)
            .DecideAsync(id, ApprovalStepStatus.Approved);

        Assert.False(afterFirst.Approval!.IsBlocked);
        Assert.Equal(emptyRoleId, afterFirst.Approval.CurrentStep!.ResolvedRoleId);
    }

    // Picking "Role" is only half a choice, so the catalogue carries the levels to
    // complete it — with the holder count, because a level with nobody in it is worth
    // seeing before it is chosen rather than after a chain stalls on it.
    [SkippableFact]
    public async Task TheCatalogueOffersTheLevelsAndSaysHowManyHoldThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ApprovalRoleDto role = Assert.Single(await Templates(provider).RolesAsync());

        Assert.Equal(_roleId, role.Id);
        Assert.Equal("HR Admin", role.Name);
        Assert.Equal(2, role.Holders);
    }

    // The count means "people who could act", not "rows in the assignment table". A
    // leaver still holding the level counted towards it, so a picker could show two
    // people behind a level the chain itself treats as empty — which is the opposite of
    // what the number is for.
    [SkippableFact]
    public async Task TheHolderCountLeavesOutPeopleWhoHaveLeft()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Guid employeeId = await seed.TenantMemberships
                .Where(membership => membership.UserId == _secondHolderUserId
                    && membership.TenantId == _tenantId)
                .Select(membership => membership.EmployeeId!.Value)
                .FirstAsync();

            Employee leaver = await seed.Employees.FirstAsync(item => item.Id == employeeId);
            leaver.Status = EmployeeStatus.Inactive;

            await seed.SaveChangesAsync();
        }

        Assert.Equal(1, Assert.Single(await Templates(provider).RolesAsync()).Holders);
    }

    // ── one person, two hats ────────────────────────────────────────────────

    // The line manager who is also the only HR Admin. Each step resolved on its own and
    // nothing read the decisions behind it, so the chain asked the same person the same
    // question twice — and the second click could tell nobody anything they had not
    // already said.
    [SkippableFact]
    public async Task AStepOnlyTheEarlierApproverCanActOnCompletesItself()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerUserId = await ManagerAndHrAsync();

        await TwoStepTemplateAsync(provider);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        Assert.True(started.Succeeded, started.Outcome.ToString());
        Assert.Equal(2, started.Approval!.Steps.Count);

        ApprovalResult decided = await As(provider, managerUserId)
            .DecideAsync(started.Approval.Id, ApprovalStepStatus.Approved);

        Assert.True(decided.Succeeded, decided.Outcome.ToString());

        // One click finished both steps and the request.
        Assert.Equal(ApprovalStatus.Approved, decided.Approval!.Status);
        Assert.All(
            decided.Approval.Steps,
            step => Assert.Equal(ApprovalStepStatus.Approved, step.Status));
    }

    // The limit of it. A second holder means the HR step is a real queue with somebody
    // else in it, so it waits rather than being carried past them.
    [SkippableFact]
    public async Task ASecondHolderKeepsTheStepWaiting()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // The manager holds HR Admin, and so do Ada and Cara from the fixture.
        Guid managerUserId = await ManagerAndHrAsync(soleHolder: false);

        await TwoStepTemplateAsync(provider);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        ApprovalResult decided = await As(provider, managerUserId)
            .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Approved);

        Assert.True(decided.Succeeded, decided.Outcome.ToString());
        Assert.Equal(ApprovalStatus.InProgress, decided.Approval!.Status);
        Assert.Equal(1, decided.Approval.CurrentStep!.Sequence);
    }

    // The subject's manager, who also holds HR Admin. Returns their account.
    //
    // Which holders exist is the variable the two tests above turn on, so the fixture's
    // own two are removed here and put back by the caller that wants them.
    private async Task<Guid> ManagerAndHrAsync(bool soleHolder = true)
    {
        Guid managerEmployeeId = Guid.NewGuid();
        Guid managerUserId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Employees.Add(new Employee
        {
            Id = managerEmployeeId,
            TenantId = _tenantId,
            FirstName = "Tunde",
            LastName = "Bakare",
            Email = "tunde@acme.com",
            Status = EmployeeStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.Users.Add(new ApplicationUser
        {
            Id = managerUserId,
            FirstName = "Tunde",
            LastName = "Bakare",
            Email = "tunde@acme.com",
            NormalizedEmail = "TUNDE@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = managerUserId,
            TenantId = _tenantId,
            EmployeeId = managerEmployeeId,
            IsOwner = false,
            Status = Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = managerUserId,
            AccessLevelId = _roleId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        if (soleHolder)
        {
            seed.UserAccessLevels.RemoveRange(
                seed.UserAccessLevels.Where(assignment =>
                    assignment.UserId == _firstHolderUserId
                    || assignment.UserId == _secondHolderUserId));
        }

        Employee subject = await seed.Employees.FirstAsync(item => item.Id == _subjectId);
        subject.ManagerId = managerEmployeeId;

        await seed.SaveChangesAsync();

        return managerUserId;
    }

    // Line manager, then HR — the shape a small company trips over.
    private async Task TwoStepTemplateAsync(ServiceProvider provider)
    {
        ApprovalTemplateResult created = await Templates(provider).CreateAsync(
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = "Leave approval",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Line manager approval",
                        Approver = ApproverResolver.LineManager,
                        Required = true,
                    },
                    new ApprovalTemplateStepRequest
                    {
                        Label = "HR review",
                        Approver = ApproverResolver.Role,
                        RoleId = _roleId,
                        Required = true,
                    },
                ],
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());
    }

    // ── the owner as the last resort ────────────────────────────────────────

    // The sole holder's own request. Before, excluding them emptied the queue and the
    // step resolved to nobody — so the one HR person in a company could not get their own
    // expense claim approved at all, and a required step left it stuck for ever. From
    // this request's point of view a level held only by its subject is a level with
    // nobody in it, which is exactly what the owner stands in for.
    [SkippableFact]
    public async Task TheSoleHoldersOwnRequestFallsToTheOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ownerUserId = await OwnerAsync();
        await TemplateAsync(provider);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.UserAccessLevels.RemoveRange(
                seed.UserAccessLevels.Where(assignment => assignment.UserId == _secondHolderUserId));

            await seed.SaveChangesAsync();
        }

        ApprovalResult started = await AboutAsync(
            provider, await EmployeeOfAsync(_firstHolderUserId));

        Assert.True(started.Succeeded, started.Outcome.ToString());

        // The owner can see it as well as decide it. A fallback that only works at the
        // moment of deciding is one nobody ever reaches.
        Assert.Single((await As(provider, ownerUserId).MyQueueAsync(new PagedQuery())).Items);

        Assert.True((await As(provider, ownerUserId)
            .DecideAsync(started.Approval!.Id, ApprovalStepStatus.Approved)).Succeeded);
    }

    // The narrowness of it. Two holders means there is a second pair of eyes, so the
    // owner is not the last resort and the request is not theirs to take.
    [SkippableFact]
    public async Task TheOwnerDoesNotCatchARequestSomebodyElseCanDecide()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ownerUserId = await OwnerAsync();
        await TemplateAsync(provider);

        await AboutAsync(provider, await EmployeeOfAsync(_firstHolderUserId));

        Assert.Empty((await As(provider, ownerUserId).MyQueueAsync(new PagedQuery())).Items);
    }

    // What the chain says it is. An optional step was being handed to the owner the
    // moment its level was empty, so marking a step skippable did everything except
    // skip it — and a new company's owner approved every holiday as a result.
    [SkippableFact]
    public async Task AnOptionalStepWithNobodyIsSkippedRatherThanGivenToTheOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await OwnerAsync();
        Guid financeId = await EmptyLevelAsync("Payroll & Finance");

        await TemplateAsync(provider, financeId, required: false);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        Assert.True(started.Succeeded, started.Outcome.ToString());
        Assert.Equal(ApprovalStatus.Approved, started.Approval!.Status);
        Assert.Equal(
            ApprovalStepStatus.Skipped,
            Assert.Single(started.Approval.Steps).Status);
    }

    // And the other half, which is why this is not simply "stop the owner standing in":
    // a required step cannot be skipped, so somebody has to be able to decide it. Money
    // leaving the company is the case that matters — the seeded Finance steps are
    // required precisely so a claim cannot be paid without anybody looking.
    [SkippableFact]
    public async Task ARequiredStepWithNobodyStillFallsToTheOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ownerUserId = await OwnerAsync();
        Guid financeId = await EmptyLevelAsync("Payroll & Finance");

        await TemplateAsync(provider, financeId, required: true);

        ApprovalResult started = await StartAsync(provider, _outsiderUserId);

        Assert.True(started.Succeeded, started.Outcome.ToString());
        Assert.Equal(ApprovalStatus.InProgress, started.Approval!.Status);

        Assert.True((await As(provider, ownerUserId)
            .DecideAsync(started.Approval.Id, ApprovalStepStatus.Approved)).Succeeded);
    }
}
