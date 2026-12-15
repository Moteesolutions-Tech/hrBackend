using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Company;
using Motee.Application.Employees;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Health;
using Motee.Domain.Organisation;
using Motee.Domain.Sickness;
using Motee.Domain.Skills;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Infrastructure.Sickness;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// What a company actually has the moment it registers.
//
// Written against the web app team's seeding checklist of 3 December 2026, which asked
// us to check each item against a freshly registered tenant rather than take their word
// for what is missing. So this registers one and reads the tables, and every claim in
// the reply back to them is a line in here.
//
// Eight seeders run inside the registration transaction — access levels, approval
// templates, leave, work schedules, employment types, benefit plans, checklists and
// workflows. The point of this file is the gaps between that list and what the screens
// need, and a test is the only honest way to find them: reading the seeders tells you
// what somebody intended, not what a tenant has.
[Collection(PostgresCollection.Name)]
public class FreshTenantSeedTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _ownerUserId;

    private async Task<ServiceProvider> RegisterAsync(string country = "NG")
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = country,
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        return provider;
    }

    private MoteeDbContext Read() => fixture.CreateContext(_tenantId);

    // ── access and permissions (checklist items 1–4) ────────────────────────

    // Their item 1 asks for an Owner access level with every module and scope all,
    // and names "the owner has no access level" as the likeliest cause of blanket
    // 403s. It is not, here: the owner holds a bypass flag instead, deliberately.
    //
    // Two reasons that is better, both recorded on ApplicationUser.IsOwner. A level
    // enumerating every module goes stale the day a new module ships, and a company
    // that deactivated the wrong level would have no way back in short of us editing
    // their database. The bypass skips the check, never the audit.
    [SkippableFact]
    public async Task TheOwnerHoldsTheBypassRatherThanAnAccessLevel()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        // The bypass is a per-company fact, so the membership is what carries it.
        Assert.True(await read.TenantMemberships.AnyAsync(
            membership => membership.UserId == _ownerUserId && membership.IsOwner));

        // Holding no level at all is the expected state, not a gap.
        Assert.False(await read.UserAccessLevels.AnyAsync(held => held.UserId == _ownerUserId));

        _ = provider;
    }

    // Their item 2. Nine levels, including the Employee one an invite falls back to.
    [SkippableFact]
    public async Task TheStarterAccessLevelsExistAndAreActive()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        List<AccessLevel> levels = await read.AccessLevels.AsNoTracking().ToListAsync();

        Assert.Equal(9, levels.Count);
        Assert.All(levels, level => Assert.Equal(AccessLevelStatus.Active, level.Status));

        // The one an invite with no level chosen has to land on.
        AccessLevel employee = Assert.Single(
            levels, level => level.TemplateSlug == "employee");

        Assert.Equal(DataScopeKind.Self, employee.Scope.Kind);

        // And the administrative one, scoped to everything.
        AccessLevel hrAdmin = Assert.Single(levels, level => level.TemplateSlug == "hrAdmin");

        Assert.Equal(DataScopeKind.All, hrAdmin.Scope.Kind);

        _ = provider;
    }

    // Their item 4, and the one place the checklist asks for something that cannot be
    // done: a check constraint, ck_users_owner_is_not_an_employee, forbids it.
    //
    // This test exists to pin that it is a decision rather than an oversight. The owner
    // is whoever bought the product; they are not necessarily a member of staff, and
    // giving them a staff record would put them on the headcount, in the org chart, in
    // the leave figures and in payroll. What follows from it — that /mine endpoints have
    // nobody to answer about — is real, and the answer is for those screens not to be
    // offered to an owner, not for the owner to be issued a fake employee record.
    [SkippableFact]
    public async Task TheOwnerIsDeliberatelyNotAnEmployee()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Guid? employeeId = await read.TenantMemberships
            .Where(membership => membership.UserId == _ownerUserId)
            .Select(membership => membership.EmployeeId)
            .FirstAsync();

        Assert.Null(employeeId);
        Assert.Empty(await read.Employees.ToListAsync());

        _ = provider;
    }

    // ── organisation structure (items 5–8) ──────────────────────────────────

    // Their item 5, flagged as a hard break: POST /employees needs a departmentId.
    [SkippableFact]
    public async Task ADepartmentExistsToHireInto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        // One, not a taxonomy. EmployeeRequest.DepartmentId is required and validated,
        // so a company with none cannot add a single person — but a seeded list of
        // Engineering, Sales and Finance would be wrong for most companies and would
        // have to be deleted before it was used. One neutral department unblocks the
        // hire and gets renamed.
        Department department = Assert.Single(
            await read.Departments.AsNoTracking().ToListAsync());

        Assert.Equal("General", department.Name);
        Assert.Equal(DepartmentStatus.Active, department.Status);

        // Nobody heads it. A company of one has no department head, and naming the
        // registrant would put them in an org chart they are not part of.
        Assert.Null(department.HeadEmployeeId);

        _ = provider;
    }

    // The hard break itself, end to end rather than by inference: the checklist says a
    // new company cannot hire, and this is the call their screen makes.
    [SkippableFact]
    public async Task ANewCompanyCanHireSomebodyImmediately()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        Guid departmentId;

        await using (MoteeDbContext read = Read())
        {
            departmentId = (await read.Departments.AsNoTracking().FirstAsync()).Id;
        }

        EmployeeResult hired = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IEmployeeService>()
            .CreateAsync(new EmployeeRequest
            {
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                Phone = "08012345678",
                JobTitle = "Engineer",
                DepartmentId = departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = EmployeeStatus.Active,
            });

        Assert.True(hired.Succeeded, hired.Outcome.ToString());
    }

    // Their item 6, declined — and this one we tried their way first and reverted it.
    //
    // Nothing is blocked without a branch: Employee.BranchId is optional and its own
    // comment says a company that has not set up branches must still be able to add
    // people. And a seeded Head Office does active harm, which only showed up once the
    // company tests ran against it:
    //
    //   - CompanyService reads the company's address off the branch marked Headquarters.
    //     A seeded one hands every new company an address nobody typed — a country and
    //     nothing else. "Saying so beats inventing one" is the comment on
    //     CompanyServiceTests.WithNoHeadOfficeThereIsNoAddress, and seeding this broke
    //     exactly that test.
    //   - The day a company records its real head office there are two, and the profile
    //     goes on showing whichever the query reaches first.
    //
    // So the Branches screen gets an empty state, which is the honest answer, and the
    // tenant's own TimeZoneId already covers scheduling until a second site exists.
    [SkippableFact]
    public async Task NoBranchIsSeededBecauseAnEmptyOneWouldInventAnAddress()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.Empty(await read.Branches.AsNoTracking().ToListAsync());

        // The thing that would have broken: the company profile has no address to show
        // and says so, rather than reporting one the company never gave.
        CompanyProfileDto profile = await provider.CreateScope().ServiceProvider
            .GetRequiredService<ICompanyService>()
            .ProfileAsync();

        Assert.Null(profile.Address);
        Assert.Null(profile.HeadOfficeBranchId);
    }

    // Their item 7.
    [SkippableFact]
    public async Task EmploymentTypesExist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.EmploymentTypeConfigs.AsNoTracking().ToListAsync());

        _ = provider;
    }

    // ── leave (items 9–13) ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task LeaveTypesExist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.LeaveTypes.AsNoTracking().ToListAsync());

        _ = provider;
    }

    [SkippableFact]
    public async Task ADefaultLeaveSchemeExists()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.LeaveSchemes.AsNoTracking().ToListAsync());

        _ = provider;
    }

    [SkippableFact]
    public async Task PublicHolidaysExistForThisYear()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.PublicHolidays.AsNoTracking().ToListAsync());

        _ = provider;
    }

    [SkippableFact]
    public async Task ALeavePolicyExists()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.LeavePolicies.AsNoTracking().ToListAsync());

        _ = provider;
    }

    // ── time and attendance (items 14–16) ───────────────────────────────────

    // Their item 14, flagged as a hard break: clock-in, lateness and timesheets all
    // need a schedule, and POST /shifts/assignments needs the id.
    [SkippableFact]
    public async Task ADefaultWorkScheduleExists()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.WorkSchedules.AsNoTracking().ToListAsync());

        _ = provider;
    }

    // ── sickness (item 17) ──────────────────────────────────────────────────

    // Their item 17. There is no sickness scheme seeder at all, unlike leave — so this
    // is a genuine gap rather than a disagreement, and the one the sickness work this
    // week kept running into: with nobody on a scheme, every record falls back to the
    // statutory rules.
    [SkippableFact]
    public async Task ADefaultSicknessSchemeExists()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        SicknessScheme scheme = Assert.Single(
            await read.SicknessSchemes.AsNoTracking().ToListAsync());

        Assert.True(scheme.IsSystem);
        Assert.Equal(SicknessSchemeStatus.Active, scheme.Status);

        // Nobody is enrolled. That is what makes this safe to ship to companies that
        // already exist: SicknessRuleResolver governs by enrolment, so a scheme with no
        // enrolments changes nobody's rules and only gives the settings screen something
        // to show and edit.
        Assert.Empty(await read.SicknessSchemeEnrolments.AsNoTracking().ToListAsync());

        _ = provider;
    }

    // The scheme reproduces the statutory fallback rather than inventing a policy.
    //
    // This is the whole safety argument for seeding one at all. SicknessRuleResolver
    // falls back to SicknessRules.Statutory when somebody is on no scheme, so if the
    // seeded scheme said anything different, the day a company enrolled its staff their
    // sickness rules would change under them without anybody deciding to.
    [SkippableFact]
    public async Task TheSeededSchemeSaysWhatTheStatutoryFallbackSays()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        SicknessScheme scheme = await read.SicknessSchemes.AsNoTracking().FirstAsync();

        SicknessRules seeded = SicknessRules.Of(scheme);
        SicknessRules fallback = SicknessRules.Statutory;

        Assert.Equal(fallback.Interview, seeded.Interview);
        Assert.Equal(fallback.InterviewAfterDays, seeded.InterviewAfterDays);
        Assert.Equal(fallback.SelfCertDays, seeded.SelfCertDays);
        Assert.Equal(fallback.NotifyOnSick, seeded.NotifyOnSick);
        Assert.Equal(fallback.NotifyOnReturn, seeded.NotifyOnReturn);

        // The one that cannot be copied across: the fallback leaves OhThresholdDays null
        // and defers to OhStages, while a scheme states a number — zero on a scheme means
        // "never refer", which is not what null means. So the seed writes the same number
        // the fallback would have resolved to.
        Assert.Equal(OhStages.ThresholdOr(fallback.OhThresholdDays), seeded.OhThresholdDays);

        _ = provider;
    }

    // Country dependent, like leave and the working week. A Nigerian scheme has no SSP
    // to top up, so its twelve days under the Labour Act are the entitlement itself; a
    // UK one grants nothing of its own and leans on SSP. Both grant something, which the
    // scheme service requires of anything Active.
    [SkippableTheory]
    [InlineData("NG", false, 12)]
    [InlineData("GB", true, 0)]
    public async Task TheSchemeFollowsTheRegistrationCountry(
        string country,
        bool appliesStatutory,
        int paidDays)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync(country);

        await using MoteeDbContext read = Read();

        SicknessScheme scheme = await read.SicknessSchemes.AsNoTracking().FirstAsync();

        Assert.Equal(appliesStatutory, scheme.ApplyStatutory);
        Assert.Equal(paidDays, scheme.Steps.Sum(step => step.Amount));

        Assert.All(scheme.Steps, step => Assert.Equal(100, step.PayPercent));

        _ = provider;
    }

    // ── approvals (items 18–20) ─────────────────────────────────────────────

    // Their item 18, flagged as a hard break, and the one worth measuring precisely:
    // they say a Workforce Request chain exists and ask us to check the other four.
    [SkippableTheory]
    [InlineData(ApprovalDocumentTypes.LeaveRequest)]
    [InlineData(ApprovalDocumentTypes.ExpenseClaim)]
    [InlineData(ApprovalDocumentTypes.LoanRequest)]
    [InlineData(ApprovalDocumentTypes.Onboarding)]
    [InlineData(ApprovalDocumentTypes.WorkforceRequest)]
    public async Task ADefaultChainExistsFor(string documentType)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.True(
            await read.ApprovalTemplates
                .AsNoTracking()
                .AnyAsync(template => template.DocumentType == documentType),
            $"No approval chain is seeded for '{documentType}'.");

        _ = provider;
    }

    // Their item 8, answered differently than they proposed.
    //
    // They are right about the symptom: every seeded chain routes a step to an access
    // level, a new company holds none of its own levels, and a step routed to an empty
    // level cannot be acted on — ApproverResolution refuses to start the chain at all, so
    // a day-one expense claim was rejected outright rather than merely stalling.
    //
    // Their fix was to give somebody the level at registration, which in practice means
    // the registrant. We have deliberately stopped doing that: it makes whoever signed up
    // the HR admin by construction, and "who are the HR admins" should be able to answer
    // "nobody yet" honestly. So the owner catches these through the bypass they already
    // hold, which lapses the moment the company appoints somebody — see
    // ApprovalRoleStepTests for the behaviour, and this for the day-one state it rests on.
    [SkippableFact]
    public async Task EverySeededRoleStepHasSomebodyBehindIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        // The template's step names the level it wants; ResolvedRoleId is the answer
        // recorded on a running approval's step, which is a different table.
        List<Guid> routedTo = await read.ApprovalTemplateSteps
            .AsNoTracking()
            .Where(step => step.RoleId != null)
            .Select(step => step.RoleId!.Value)
            .Distinct()
            .ToListAsync();

        Skip.If(routedTo.Count == 0, "No seeded step routes to an access level.");

        List<Guid> held = await read.UserAccessLevels
            .AsNoTracking()
            .Select(assignment => assignment.AccessLevelId)
            .Distinct()
            .ToListAsync();

        // The state their item describes, asserted rather than assumed: on day one these
        // levels are empty. If that ever stops being true the fallback below is no longer
        // what is carrying these steps, and this test should be the one to say so.
        Assert.All(routedTo, levelId => Assert.DoesNotContain(levelId, held));

        // And the account that catches them. One per tenant, holding no level itself.
        TenantMembership owner = Assert.Single(
            await read.TenantMemberships.AsNoTracking()
                .Where(membership => membership.IsOwner)
                .ToListAsync());

        Assert.DoesNotContain(
            owner.UserId,
            await read.UserAccessLevels.AsNoTracking()
                .Select(assignment => assignment.UserId)
                .ToListAsync());

        _ = provider;
    }

    [SkippableFact]
    public async Task StarterWorkflowTemplatesExist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.Workflows.AsNoTracking().ToListAsync());

        _ = provider;
    }

    // ── onboarding (items 21–24) ────────────────────────────────────────────

    [SkippableFact]
    public async Task NewStarterChecklistItemsExist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.ChecklistItems.AsNoTracking().ToListAsync());

        _ = provider;
    }

    // ── documents (item 25) ─────────────────────────────────────────────────

    // Their item 25, flagged as a hard break: POST /documents needs a folderId.
    [SkippableFact]
    public async Task CompanyDocumentFoldersExist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        List<DocumentFolder> folders = await read.DocumentFolders
            .AsNoTracking()
            .ToListAsync();

        // Only the ones the product itself files into, all System so none can be
        // deleted out from under a screen that reaches it by purpose. Archive, Shared
        // and Trash are views the client draws rather than rows anything files into —
        // trashing sets HrDocument.TrashedAt, it does not move the row.
        DocumentFolder root = Assert.Single(folders, folder => folder.ParentId is null);

        Assert.Equal("Company Documents", root.Name);
        Assert.Equal(FolderType.System, root.Type);

        Assert.Equal(
            ["Certificates", "Contracts", "Policies"],
            folders.Where(folder => folder.ParentId == root.Id)
                .Select(folder => folder.Name)
                .Order(StringComparer.Ordinal));

        Assert.All(folders, folder => Assert.Equal(FolderType.System, folder.Type));
        Assert.All(folders, folder => Assert.False(Documents.IsDeletable(folder)));

        _ = provider;
    }

    // ── benefits and billing (items 26–27) ──────────────────────────────────

    [SkippableFact]
    public async Task BenefitCoverageLevelsExist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.NotEmpty(await read.BenefitCoverageLevels.AsNoTracking().ToListAsync());

        _ = provider;
    }

    // ── optional starter content (items 31–34) ──────────────────────────────
    //
    // Grouped into one test because nothing breaks without any of them and the answer
    // is the same for all three. Named so the reply can quote a number rather than a
    // guess.
    //
    // Skills used to be the fourth. They were moved out when it turned out nothing
    // breaking is not the same as nothing suffering: see TheStarterSkillCatalogueIsSeeded.
    [SkippableFact]
    public async Task OptionalStarterContentIsAbsent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        Assert.Empty(await read.Courses.AsNoTracking().ToListAsync());
        Assert.Empty(await read.HelpdeskFaqs.AsNoTracking().ToListAsync());
        Assert.Empty(await read.KnowledgeArticles.AsNoTracking().ToListAsync());

        _ = provider;
    }

    // Skills are the exception among the starter content, because the catalogue is not
    // only content — it is the list a joiner's own skills are matched against, and the
    // only list. POST /skills needs organization.employees + Create, which a joiner does
    // not have and no screen calls anyway, so an empty catalogue is one that stays
    // empty: no suggestions in the wizard, nothing for a listed skill to match, and a
    // joiner finishing onboarding told that HR can add it for them.
    [SkippableFact]
    public async Task TheStarterSkillCatalogueIsSeeded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await RegisterAsync();

        await using MoteeDbContext read = Read();

        List<Skill> seeded = await read.Skills.AsNoTracking().ToListAsync();

        Assert.Equal(
            [.. SkillCatalogueSeeds.All.Select(seed => seed.Name).Order()],
            [.. seeded.Select(skill => skill.Name).Order()]);

        // Active, or the catalogue the joiner is offered is empty for a different
        // reason: the wizard filters to the ones still on offer.
        Assert.All(seeded, skill => Assert.True(skill.IsActive));

        // The tenant's own rows. Registration runs before any tenant is current, so
        // nothing stamps this and a seeder that forgets writes them against Guid.Empty,
        // where the query filter will never find them again.
        Assert.All(seeded, skill => Assert.NotEqual(Guid.Empty, skill.TenantId));
        Assert.Single(seeded.Select(skill => skill.TenantId).Distinct());

        _ = provider;
    }
}
