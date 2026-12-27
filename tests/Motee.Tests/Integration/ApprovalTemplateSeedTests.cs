using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Domain.Approvals;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// What a company has on day one. A tenant that registers and immediately onboards
// somebody must not be stopped by there being no chain configured — and equally must not
// find templates for modules that do not exist.
[Collection(PostgresCollection.Name)]
public class ApprovalTemplateSeedTests(PostgresFixture fixture)
{
    private static RegisterTenantRequest Request() => new()
    {
        FirstName = "Ada",
        LastName = "Okafor",
        Email = "ada@acme.com",
        CompanyName = "Acme Corporation",
        Password = "correct-horse",
        CountryCode = "NG",
    };

    private async Task<(Guid TenantId, ServiceProvider Provider)> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(Request());
        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = registration.TenantId;

        return (registration.TenantId, provider);
    }

    private static IApprovalTemplateService Templates(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IApprovalTemplateService>();

    [SkippableFact]
    public async Task ANewCompanyCanStartAnOnboardingApprovalImmediately()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        ApprovalTemplateDto template = Assert.Single(
            await Templates(owned).ListAsync(ApprovalDocumentTypes.Onboarding));

        Assert.True(template.IsDefault);
        Assert.True(template.IsActive);
        Assert.Equal(2, template.Steps.Count);
        Assert.Equal(ApproverResolver.LineManager, template.Steps[0].Approver);
        Assert.Equal(ApproverResolver.DepartmentHead, template.Steps[1].Approver);
    }

    // The department head step is optional on purpose. A department with no head is
    // ordinary in a young company, and a required step there would leave every onboarding
    // stuck behind a person who does not exist.
    [SkippableFact]
    public async Task TheDepartmentHeadStepIsOptional()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        ApprovalTemplateDto template = Assert.Single(
            await Templates(owned).ListAsync(ApprovalDocumentTypes.Onboarding));

        Assert.True(template.Steps[0].Required);
        Assert.False(template.Steps[1].Required);
    }

    // Leave is the chain that mattered most and was missing longest. Without it
    // LeaveRequestService takes its TemplateNotFound branch and approves the booking on
    // submission — so on a new tenant every holiday self-approved and no manager ever saw
    // one. The frontend's own builder teaches line manager then HR Manager, and this is
    // that chain.
    [SkippableFact]
    public async Task ANewCompanyRoutesLeaveToTheLineManagerAndHr()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        ApprovalTemplateDto template = Assert.Single(
            await Templates(owned).ListAsync(ApprovalDocumentTypes.LeaveRequest));

        Assert.True(template.IsDefault);
        Assert.True(template.IsActive);
        Assert.Equal(2, template.Steps.Count);

        Assert.Equal(ApproverResolver.LineManager, template.Steps[0].Approver);

        // HR second, naming the level rather than a person.
        Assert.Equal(ApproverResolver.Role, template.Steps[1].Approver);
        Assert.NotNull(template.Steps[1].RoleId);

        // Both optional, and that is the whole design of this chain.
        //
        // A new company has nobody holding HR Manager and its first employees report to
        // nobody. A required step against either would accept the booking and then block
        // it for ever, which is worse than the self-approving it replaced — at least that
        // gave an answer. Optional means each step is taken by whoever is actually there
        // and skipped where nobody is, so leave works on day one and tightens up by
        // itself as the company fills the jobs in.
        Assert.All(template.Steps, step => Assert.False(step.Required));
    }

    // Modelled on the headcount chain rather than the expense one: an expense claim is
    // spending that has already happened, and a salary is a cost the company takes on
    // indefinitely. Three steps because three different questions are being asked —
    // whether the person has earned it, whether the policy allows it, and whether the
    // budget carries it.
    [SkippableFact]
    public async Task ASalaryChangeGoesToTheLineManagerThenHrThenFinance()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        ApprovalTemplateDto template = Assert.Single(
            await Templates(owned).ListAsync(ApprovalDocumentTypes.SalaryChange));

        Assert.True(template.IsDefault);
        Assert.True(template.IsActive);
        Assert.Equal(3, template.Steps.Count);

        // Optional, for the reason every positional step here is: somebody who reports
        // to nobody yet would otherwise have their raise stranded behind a person who
        // does not exist.
        Assert.Equal(ApproverResolver.LineManager, template.Steps[0].Approver);
        Assert.False(template.Steps[0].Required);

        // Both required, and both naming a level rather than a person. Required because
        // this is money the company commits to indefinitely, and a step that could be
        // skipped for want of a configured person is a raise nobody checked.
        Assert.All(template.Steps.Skip(1), step =>
        {
            Assert.Equal(ApproverResolver.Role, step.Approver);
            Assert.NotNull(step.RoleId);
            Assert.True(step.Required);
        });

        // Which levels, not merely that there are some.
        //
        // This is the assertion that matters, and asserting only RoleId != null is what
        // let the first version of this chain route its HR step to HR Manager — a level
        // that does not hold employee.pay, so the person asked to check a salary against
        // the pay policy could not open a screen that shows pay. HR Admin does hold it,
        // and is who the loan chain — the other money chain — already asks.
        await using MoteeDbContext read = fixture.CreateContext();

        Dictionary<Guid, string?> slugs = await read.AccessLevels
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToDictionaryAsync(level => level.Id, level => level.TemplateSlug);

        Assert.Equal(
            ["hrAdmin", "finance"],
            template.Steps.Skip(1).Select(step => slugs[step.RoleId!.Value]));
    }

    // A screen full of templates for job vacancies and contracts — neither of which
    // the product does — teaches people the screen lies. A category gets a default when
    // the module that starts it exists, and gains one the day that module ships.
    //
    // Expenses earned its place here when the claims module landed, headcount requests
    // when theirs did, salary changes when compensation did, exits when offboarding
    // started its chain, and branch moves when postings became a history rather than a
    // field. The document types still absent have not, and this is what keeps them out.
    [SkippableFact]
    public async Task NothingIsSeededForModulesThatDoNotExist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        IReadOnlyList<ApprovalTemplateDto> all = await Templates(owned).ListAsync();

        Assert.Equal(
            [
                ApprovalDocumentTypes.BranchMove,
                ApprovalDocumentTypes.ExpenseClaim,
                ApprovalDocumentTypes.LeaveRequest,
                ApprovalDocumentTypes.LoanRequest,
                ApprovalDocumentTypes.OffboardingClearance,
                ApprovalDocumentTypes.Onboarding,
                ApprovalDocumentTypes.SalaryChange,
                ApprovalDocumentTypes.WorkforceRequest,
            ],
            all.Select(template => template.DocumentType)
                .Distinct()
                .Order(StringComparer.Ordinal));
    }

    // Seeded as a starting point companies own, like the access levels beside it — not as
    // a protected system template they would have to copy before changing anything.
    [SkippableFact]
    public async Task TheSeededChainIsTheTenantsToEdit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        ApprovalTemplateDto seeded = Assert.Single(
            await Templates(owned).ListAsync(ApprovalDocumentTypes.Onboarding));

        Assert.False(seeded.IsSystem);

        ApprovalTemplateResult edited = await Templates(owned).UpdateAsync(
            seeded.Id,
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.Onboarding,
                Name = "Our onboarding",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Line manager approval",
                        Approver = ApproverResolver.LineManager,
                        Required = true,
                    },
                ],
            });

        Assert.True(edited.Succeeded);
        Assert.Equal("Our onboarding", edited.Template!.Name);
    }

    // Registration runs before any tenant is current, so the context has nothing to stamp
    // these from — the seeder sets it explicitly. Getting that wrong writes rows the
    // query filter can never return.
    [SkippableFact]
    public async Task TheSeededChainBelongsToTheTenantThatRegistered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await using MoteeDbContext unfiltered = fixture.CreateContext();

        List<ApprovalTemplate> templates =
            await unfiltered.ApprovalTemplates.IgnoreQueryFilters().ToListAsync();

        // One per module that starts a chain — onboarding, expense claims,
        // headcount requests, staff loans, leave, salary changes, exits and branch moves.
        Assert.Equal(8, templates.Count);
        Assert.All(templates, template => Assert.Equal(tenantId, template.TenantId));

        Assert.All(
            await unfiltered.ApprovalTemplateSteps.IgnoreQueryFilters().ToListAsync(),
            step => Assert.Equal(tenantId, step.TenantId));
    }

    // ── which version you are looking at ──

    private static ApprovalTemplateRequest Chain(string name) => new()
    {
        DocumentType = ApprovalDocumentTypes.Onboarding,
        Name = name,
        IsDefault = true,
        Steps =
        [
            new ApprovalTemplateStepRequest
            {
                Label = "Line manager approval",
                Approver = ApproverResolver.LineManager,
                Required = true,
            },
        ],
    };

    [SkippableFact]
    public async Task AChainSaysWhichVersionYouAreLookingAt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        ApprovalTemplateDto listed = Assert.Single(
            await Templates(owned).ListAsync(ApprovalDocumentTypes.Onboarding));

        Assert.False(string.IsNullOrWhiteSpace(listed.RowVersion));
        Assert.Equal(
            listed.RowVersion,
            (await Templates(owned).GetAsync(listed.Id))!.RowVersion);
    }

    [SkippableFact]
    public async Task SavingAChainAgainstAVersionThatHasMovedOnIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        ApprovalTemplateDto seeded = Assert.Single(
            await Templates(owned).ListAsync(ApprovalDocumentTypes.Onboarding));

        // Somebody else gets there first. A chain builder sends the whole chain on every
        // save, so the loser here would not be overwriting one field — it would be
        // putting back every step the other person had just removed.
        ApprovalTemplateResult theirs = await Templates(owned).UpdateAsync(
            seeded.Id, Chain("Our onboarding") with { RowVersion = seeded.RowVersion });

        Assert.True(theirs.Succeeded, theirs.Outcome.ToString());
        Assert.NotEqual(seeded.RowVersion, theirs.Template!.RowVersion);

        Assert.Equal(
            ApprovalTemplateOutcome.StaleVersion,
            (await Templates(owned).UpdateAsync(
                seeded.Id, Chain("Their onboarding") with { RowVersion = seeded.RowVersion }))
                .Outcome);

        Assert.Equal("Our onboarding", (await Templates(owned).GetAsync(seeded.Id))!.Name);
    }

    [SkippableFact]
    public async Task AChainSaveWithNoVersionIsStillAccepted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        ApprovalTemplateDto seeded = Assert.Single(
            await Templates(owned).ListAsync(ApprovalDocumentTypes.Onboarding));

        Assert.True(
            (await Templates(owned).UpdateAsync(seeded.Id, Chain("Our onboarding")))
                .Succeeded);
    }
}
