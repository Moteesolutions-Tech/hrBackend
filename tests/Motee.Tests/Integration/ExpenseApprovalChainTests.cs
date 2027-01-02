using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Expenses;
using Motee.Application.Organisation;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Expenses;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The chain that decides a claim.
//
// The claim's own lifecycle says approving and rejecting "belong to the approval engine —
// the claim follows the chain rather than deciding for itself", and nothing was making it
// follow. Every claim stayed Submitted however its chain settled: never Approved, so
// finance could never mark it paid, and never Rejected, so a refusal reached the person
// who filed it as silence.
//
// The symptom reported from the test run was a 409 on the payment step — the chain was
// finished, the claim was not, and the only move left on a Submitted claim is to send it
// back.
//
// Written before the observer.
[Collection(PostgresCollection.Name)]
public class ExpenseApprovalChainTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _managerId;
    private Guid _filerId;
    private Guid _filerUserId;
    private Guid _managerUserId;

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

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _managerId = await HireAsync(provider, "Cara", "cara@acme.com");
        _filerId = await HireAsync(provider, "Bola", "bola@acme.com", managerId: _managerId);

        _managerUserId = await AccountAsync(provider, _managerId, "Cara");
        _filerUserId = await AccountAsync(provider, _filerId, "Bola");

        await ChainOfOneAsync(provider);

        Acting(provider, _filerUserId);

        return provider;
    }

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        string email,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    private async Task<Guid> AccountAsync(
        ServiceProvider provider,
        Guid employeeId,
        string first)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}-{userId:N}@acme.com",
            NormalizedEmail = $"{first.ToUpperInvariant()}-{userId:N}@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    // The seeded expense chain's second step waits on whoever holds Payroll & Finance,
    // which in a company this young is nobody — so it would block before it finished.
    // Rewritten to the one step these tests are about, which is also what a real company
    // does with a seeded default: edit it.
    private static async Task ChainOfOneAsync(ServiceProvider provider)
    {
        IApprovalTemplateService templates = Resolve<IApprovalTemplateService>(provider);

        ApprovalTemplateDto seeded =
            (await templates.ListAsync(ApprovalDocumentTypes.ExpenseClaim)).Single();

        ApprovalTemplateResult updated = await templates.UpdateAsync(
            seeded.Id,
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.ExpenseClaim,
                Name = "Claim sign-off",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Line manager",
                        Approver = ApproverResolver.LineManager,
                        Required = true,
                    },
                ],
            });

        Assert.True(updated.Succeeded, updated.Outcome.ToString());
    }

    private static void Acting(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IExpenseClaimService Claims(ServiceProvider provider) =>
        Resolve<IExpenseClaimService>(provider);

    private static ExpenseClaimRequest Claim() => new()
    {
        Title = "Client dinner",
        Category = ExpenseCategory.Meals,
        Amount = 42_500m,
        Currency = "NGN",
        Merchant = "Terra Kulture",
        IncurredOn = new DateOnly(2026, 4, 2),
    };

    private async Task<ExpenseClaimDto> SubmittedAsync(ServiceProvider provider)
    {
        IExpenseClaimService claims = Claims(provider);

        Guid id = (await claims.CreateAsync(Claim())).Claim!.Id;

        ExpenseResult submitted = await claims.SubmitAsync(id);

        Assert.True(submitted.Succeeded, $"{submitted.Outcome} / {submitted.Reason}");
        Assert.Equal(ExpenseStatus.Submitted, submitted.Claim!.Status);
        Assert.NotNull(submitted.Claim.Review);

        return submitted.Claim;
    }

    private async Task DecideAsync(
        ServiceProvider provider,
        Guid instanceId,
        ApprovalStepStatus decision,
        string? note = null)
    {
        Acting(provider, _managerUserId);

        ApprovalResult decided = await Resolve<IApprovalService>(provider)
            .DecideAsync(instanceId, decision, note);

        Assert.True(decided.Succeeded, $"{decided.Outcome} / {decided.Reason}");

        Acting(provider, _filerUserId);
    }

    private static async Task<ExpenseStatus> StatusAsync(
        ServiceProvider provider,
        Guid claimId) =>
        (await Claims(provider).GetAsync(claimId, Viewer.Everything))!.Status;

    [SkippableFact]
    public async Task AnApprovedChainApprovesTheClaim()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        await DecideAsync(
            provider, claim.Review!.Id, ApprovalStepStatus.Approved);

        Assert.Equal(ExpenseStatus.Approved, await StatusAsync(provider, claim.Id));
    }

    // The point of the whole thing: an approved claim is the one state finance can pay
    // from, and until the observer existed no claim ever reached it.
    [SkippableFact]
    public async Task AndTheMoneyCanThenGoOut()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        await DecideAsync(
            provider, claim.Review!.Id, ApprovalStepStatus.Approved);

        ExpenseResult paid = await Claims(provider).ReimburseAsync(claim.Id);

        Assert.True(paid.Succeeded, $"{paid.Outcome} / {paid.Reason}");
        Assert.Equal(ExpenseStatus.Reimbursed, paid.Claim!.Status);
    }

    [SkippableFact]
    public async Task ARejectedChainRejectsTheClaim()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        await DecideAsync(
            provider,
            claim.Review!.Id,
            ApprovalStepStatus.Rejected,
            "Outside the entertainment policy.");

        Assert.Equal(ExpenseStatus.Rejected, await StatusAsync(provider, claim.Id));
    }

    // A chain sent back for changes puts the claim back in front of the person who filed
    // it, flagged — the same place and the same flag ReturnAsync uses, so both routes to
    // "fix this and send it again" read alike.
    [SkippableFact]
    public async Task AReturnedChainReopensTheClaimAsADraft()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        await DecideAsync(
            provider,
            claim.Review!.Id,
            ApprovalStepStatus.Returned,
            "No receipt attached.");

        ExpenseClaimDto reopened =
            (await Claims(provider).GetAsync(claim.Id, Viewer.Everything))!;

        Assert.Equal(ExpenseStatus.Draft, reopened.Status);
        Assert.True(reopened.Returned);
        Assert.Equal("No receipt attached.", reopened.ReturnedReason);
    }

    // ── telling the person who filed it ─────────────────────────────────────
    //
    // The other half of the silence this file was written about. Following the chain
    // fixed the claim's status; it did not tell the person owed the money, so a
    // rejection still reached them as nothing at all.
    //
    // Added here rather than in a file of their own because the setup is the chain's:
    // every one of these is a thing the chain decides, and a second copy of this
    // arrangement is a second answer to "what does a decided claim look like".

    [SkippableFact]
    public async Task AnApprovedClaimTellsThePersonWhoFiledIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        await DecideAsync(provider, claim.Review!.Id, ApprovalStepStatus.Approved);

        Domain.Notifications.Notification notice = Assert.Single(await NoticesAsync());

        Assert.Equal(_filerUserId, notice.UserId);
        Assert.Contains("approved", notice.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NGN 42,500.00", notice.Body, StringComparison.Ordinal);
        Assert.Equal($"/employee/expenses/{claim.Id}", notice.Href);
    }

    // The approver's own words travel with it. A claim refused without a reason is a
    // claim nobody can argue with or correct.
    [SkippableFact]
    public async Task ARejectedClaimCarriesTheReasonItWasRefusedFor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        await DecideAsync(
            provider,
            claim.Review!.Id,
            ApprovalStepStatus.Rejected,
            "Outside the entertainment policy.");

        Domain.Notifications.Notification notice = Assert.Single(await NoticesAsync());

        Assert.Contains("rejected", notice.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "Outside the entertainment policy.", notice.Body, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AReturnedClaimSaysWhatToChange()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        await DecideAsync(
            provider, claim.Review!.Id, ApprovalStepStatus.Returned, "No receipt attached.");

        Domain.Notifications.Notification notice = Assert.Single(await NoticesAsync());

        Assert.Contains("sent back", notice.Title, StringComparison.Ordinal);
        Assert.Contains("No receipt attached.", notice.Body, StringComparison.Ordinal);
    }

    // The one the filer is actually waiting for. Approval is a promise; this is the
    // money — and it replaces the approval notice rather than queueing behind it, so the
    // bell carries one live row per claim saying the latest thing.
    [SkippableFact]
    public async Task BeingPaidReplacesTheApprovalNoticeRatherThanJoiningIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        await DecideAsync(provider, claim.Review!.Id, ApprovalStepStatus.Approved);

        Assert.True((await Claims(provider).ReimburseAsync(claim.Id)).Succeeded);

        Domain.Notifications.Notification notice = Assert.Single(await NoticesAsync());

        Assert.Contains("paid", notice.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("has been paid", notice.Body, StringComparison.Ordinal);
    }

    // Sent back by hand rather than by the chain. The two routes reach the filer the
    // same way, because from their side it is the same news.
    [SkippableFact]
    public async Task AClaimSentBackByHandReachesThemToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ExpenseClaimDto claim = await SubmittedAsync(provider);

        Assert.True((await Claims(provider)
            .ReturnAsync(claim.Id, "Split this into two claims.")).Succeeded);

        Domain.Notifications.Notification notice = Assert.Single(await NoticesAsync());

        Assert.Contains("sent back", notice.Title, StringComparison.Ordinal);
        Assert.Contains(
            "Split this into two claims.", notice.Body, StringComparison.Ordinal);
    }

    // Every expense notice raised for this company, whoever it reached. Read as a whole
    // rather than filtered by recipient, because "who else heard about somebody's
    // expenses" is part of what these assert.
    private async Task<List<Domain.Notifications.Notification>> NoticesAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .ToListAsync(read.Notifications
                .Where(notice =>
                    notice.Kind == Domain.Notifications.NotificationKind.ExpenseDecided));
    }
}
