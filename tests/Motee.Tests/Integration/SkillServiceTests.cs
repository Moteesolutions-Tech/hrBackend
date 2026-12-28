using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Application.Skills;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Skills;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Skills: the catalogue, who holds what, and where the company is short.
//
// The gap is what this is really about, and three of its rules only show up against a
// database. The required count comes from a position's whole headcount, so four seats
// needing a skill count as four. The bar is the highest level any job demands, so
// somebody at Working does not count as available for an Expert seat. And the figure is
// narrowed to the viewer, because a company-wide shortfall is arithmetic over people a
// department-scoped manager cannot read.
[Collection(PostgresCollection.Name)]
public class SkillServiceTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _engineeringId;
    private Guid _salesId;
    private Guid _adaId;
    private Guid _benId;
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
            CountryCode = "GB",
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
            // Registration seeds a starter catalogue. These tests are about what the
            // service does with a catalogue — added, retired, deleted, counted — so
            // they own theirs outright rather than asserting around twenty-eight rows
            // they did not put there. That the starter list arrives at all is
            // FreshTenantSeedTests' business, and nothing is pointing at these yet.
            seed.Skills.RemoveRange(await seed.Skills.ToListAsync());

            _adaId = Add(seed, "Ada", "Okafor", _engineeringId);
            _benId = Add(seed, "Ben", "Adeyemi", _engineeringId);
            _salesPersonId = Add(seed, "Chidi", "Nwosu", _salesId);

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private Guid Add(MoteeDbContext seed, string first, string last, Guid departmentId)
    {
        Guid id = Guid.NewGuid();

        seed.Employees.Add(new Employee
        {
            Id = id,
            TenantId = _tenantId,
            FirstName = first,
            LastName = last,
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

    private static ISkillService Skills(ServiceProvider provider) =>
        Resolve<ISkillService>(provider);

    private static async Task<Guid> SkillAsync(
        ServiceProvider provider,
        string name,
        SkillCategory category = SkillCategory.Technical)
    {
        SkillResult created = await Skills(provider)
            .CreateAsync(new SkillRequest { Name = name, Category = category });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Skill!.Id;
    }

    // A position with a headcount and a required skill, which is what makes a gap
    // computable at all.
    private async Task<Guid> PositionAsync(
        string title,
        Guid departmentId,
        int headcount,
        Guid skillId,
        SkillProficiency minimum,
        bool essential = true)
    {
        Guid positionId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Positions.Add(new Domain.Organisation.Position
        {
            Id = positionId,
            TenantId = _tenantId,
            Title = title,
            DepartmentId = departmentId,
            Headcount = headcount,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        // Saved before the requirement that points at it. EF is free to order inserts
        // within one call, and the foreign key fails if the requirement goes first.
        await seed.SaveChangesAsync();

        seed.PositionSkills.Add(new PositionSkill
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            PositionId = positionId,
            SkillId = skillId,
            Minimum = minimum,
            Essential = essential,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return positionId;
    }

    // ── the catalogue ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ASkillIsAddedAndListed()
    {
        ServiceProvider provider = await ArrangeAsync();

        await SkillAsync(provider, "Cloud Architecture", SkillCategory.Technical);

        SkillDto skill = Assert.Single(await Skills(provider).ListAsync());

        Assert.Equal("Cloud Architecture", skill.Name);
        Assert.Equal(SkillCategory.Technical, skill.Category);
        Assert.True(skill.IsActive);
        Assert.Equal(0, skill.HeldByCount);
    }

    // Two rows with one name would split the gap figure in half.
    [SkippableFact]
    public async Task TwoSkillsCannotShareAName()
    {
        ServiceProvider provider = await ArrangeAsync();

        await SkillAsync(provider, "Cloud Architecture");

        SkillResult second = await Skills(provider)
            .CreateAsync(new SkillRequest { Name = "cloud architecture" });

        Assert.Equal(SkillOutcome.DuplicateName, second.Outcome);
    }

    [SkippableFact]
    public async Task ASkillWithNoNameIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            SkillOutcome.NameRequired,
            (await Skills(provider).CreateAsync(new SkillRequest { Name = "  " })).Outcome);
    }

    // A skill nobody holds and no job asks for is deleted outright.
    [SkippableFact]
    public async Task AnUnusedSkillIsDeleted()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = await SkillAsync(provider, "Fortran");

        SkillResult removed = await Skills(provider).RemoveAsync(id);

        Assert.Equal(SkillOutcome.Succeeded, removed.Outcome);
        Assert.Empty(await Skills(provider).ListAsync(includeRetired: true));
    }

    // One somebody has been assessed against is retired instead: deleting it would
    // erase the assessment, and the caller is told which happened.
    [SkippableFact]
    public async Task ASkillSomebodyHoldsIsRetiredRatherThanDeleted()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = await SkillAsync(provider, "Cloud Architecture");

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(id, SkillProficiency.Expert)]);

        SkillResult removed = await Skills(provider).RemoveAsync(id);

        Assert.Equal(SkillOutcome.Retired, removed.Outcome);
        Assert.False(removed.Skill!.IsActive);

        // Gone from the working list, still there when asked for.
        Assert.Empty(await Skills(provider).ListAsync());
        Assert.Single(await Skills(provider).ListAsync(includeRetired: true));
    }

    // ── an employee's skills ────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnEmployeesSkillsAreSavedAndReadBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");
        Guid people = await SkillAsync(provider, "People Management", SkillCategory.Leadership);

        EmployeeSkillResult saved = await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything,
            _adaId,
            [
                Holds(cloud, SkillProficiency.Expert, "2026-02-01"),
                Holds(people, SkillProficiency.Working, "2026-02-01"),
            ]);

        Assert.True(saved.Succeeded, saved.Outcome.ToString());

        IReadOnlyList<EmployeeSkillDto>? held =
            await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId);

        Assert.Equal(2, held!.Count);
        Assert.Contains(held, row => row.Skill == "Cloud Architecture"
            && row.Proficiency == SkillProficiency.Expert);
        Assert.All(held, row => Assert.False(row.Stale));
    }

    // C4. The row's own id, which this was the only one of the four profile lists not to
    // return — qualifications, languages and aspirations all carry theirs, and skills
    // differed only because its DTO lives on this service rather than beside them.
    //
    // Not cosmetic. A record change request names the row it is about by RecordId, and
    // for a skill that is EmployeeSkill.Id — so without this an employee could ask to add
    // a skill and never to change or remove one. The approval path for both has been
    // there all along with no way for a client to address it.
    [SkippableFact]
    public async Task EachHeldSkillCarriesItsOwnRowId()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(cloud, SkillProficiency.Expert)]);

        EmployeeSkillDto held = Assert.Single(
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!);

        Assert.NotEqual(Guid.Empty, held.Id);

        // Its own id, not the catalogue skill's. Two people holding the same skill are
        // two rows, and a request to remove "Cloud Architecture" has to say whose.
        Assert.NotEqual(held.SkillId, held.Id);
        Assert.Equal(cloud, held.SkillId);

        // And it is the row the approval path would find.
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.True(await read.EmployeeSkills
            .AsNoTracking()
            .AnyAsync(row => row.Id == held.Id && row.EmployeeId == _adaId));
    }

    // A row that survives a save keeps its id.
    //
    // The list is replaced wholesale, which is right — a skill left out is a skill
    // removed — but it used to be replaced by deleting every row and inserting new ones
    // with fresh guids, even the untouched ones. A pending change request holds the old
    // id in RecordId, so adding any unrelated skill to somebody renumbered the row their
    // request was about and the approval could no longer find it: an employee asked to
    // change their Excel level, HR added a different skill, and the request became
    // unapprovable although the employee still held Excel.
    [SkippableFact]
    public async Task ASkillThatSurvivesASaveKeepsItsRowId()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid excel = await SkillAsync(provider, "Excel");
        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(excel, SkillProficiency.Awareness)]);

        Guid before = Assert.Single(
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!).Id;

        // Somebody adds an unrelated skill. Excel is still in the list.
        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything,
            _adaId,
            [Holds(excel, SkillProficiency.Awareness), Holds(cloud, SkillProficiency.Expert)]);

        IReadOnlyList<EmployeeSkillDto> held =
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!;

        Assert.Equal(before, held.Single(row => row.SkillId == excel).Id);

        // The new one is new, so it has an id of its own.
        Assert.NotEqual(before, held.Single(row => row.SkillId == cloud).Id);
    }

    // Changing a proficiency keeps the row as well: it is the same holding, assessed
    // again, and a request about it must stay answerable.
    [SkippableFact]
    public async Task ChangingAProficiencyKeepsTheRowId()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid excel = await SkillAsync(provider, "Excel");

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(excel, SkillProficiency.Awareness)]);

        Guid before = Assert.Single(
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!).Id;

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(excel, SkillProficiency.Advanced)]);

        EmployeeSkillDto after = Assert.Single(
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!);

        Assert.Equal(before, after.Id);
        Assert.Equal(SkillProficiency.Advanced, after.Proficiency);
    }

    // A skill taken out and put back is a new holding. Keeping the old id would mean a
    // request raised against the first one silently applying to the second.
    [SkippableFact]
    public async Task ASkillRemovedAndAddedAgainIsANewRow()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid excel = await SkillAsync(provider, "Excel");

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(excel, SkillProficiency.Awareness)]);

        Guid before = Assert.Single(
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!).Id;

        await Skills(provider).SaveForEmployeeAsync(Viewer.Everything, _adaId, []);

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(excel, SkillProficiency.Awareness)]);

        Assert.NotEqual(
            before,
            Assert.Single((await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!).Id);
    }

    // Submitted wholesale, so a skill left out is a skill removed. Patching one at a
    // time would make a removal indistinguishable from an omission.
    [SkippableFact]
    public async Task SavingSkillsReplacesTheWholeList()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");
        Guid people = await SkillAsync(provider, "People Management", SkillCategory.Leadership);

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything,
            _adaId,
            [Holds(cloud, SkillProficiency.Expert), Holds(people, SkillProficiency.Working)]);

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(cloud, SkillProficiency.Advanced)]);

        IReadOnlyList<EmployeeSkillDto>? held =
            await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId);

        EmployeeSkillDto row = Assert.Single(held!);

        Assert.Equal("Cloud Architecture", row.Skill);
        Assert.Equal(SkillProficiency.Advanced, row.Proficiency);
    }

    [SkippableFact]
    public async Task TheSameSkillTwiceIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        EmployeeSkillResult saved = await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything,
            _adaId,
            [Holds(cloud, SkillProficiency.Expert), Holds(cloud, SkillProficiency.Working)]);

        Assert.Equal(SkillOutcome.DuplicateSkill, saved.Outcome);
    }

    [SkippableFact]
    public async Task ASkillOutsideTheCatalogueIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        EmployeeSkillResult saved = await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(Guid.NewGuid(), SkillProficiency.Expert)]);

        Assert.Equal(SkillOutcome.UnknownSkill, saved.Outcome);
    }

    // An assessment nobody has revisited is not wrong, but it is not current either.
    [SkippableFact]
    public async Task AnOldAssessmentReadsAsStale()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(cloud, SkillProficiency.Expert, "2023-01-01")]);

        EmployeeSkillDto row = Assert.Single(
            (await Skills(provider).ForEmployeeAsync(Viewer.Everything, _adaId))!);

        Assert.True(row.Stale);
    }

    // ── the gap ─────────────────────────────────────────────────────────────

    // Four seats need it, one person has it: a gap of three, and critical.
    [SkippableFact]
    public async Task AGapCountsThePositionsWholeHeadcount()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        await PositionAsync(
            "Platform Engineer", _engineeringId, headcount: 4, cloud, SkillProficiency.Working);

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(cloud, SkillProficiency.Expert)]);

        SkillGap gap = Assert.Single(
            await Skills(provider).GapAsync(Viewer.Everything, new SkillGapQuery()));

        Assert.Equal(4, gap.RequiredCount);
        Assert.Equal(1, gap.AvailableCount);
        Assert.Equal(3, gap.GapCount);
        Assert.Equal(25, gap.CoveragePercent);
        Assert.Equal(SkillGapSeverity.Critical, gap.Severity);
    }

    // Somebody at Working does not count as available for a seat demanding Expert. The
    // bar is the highest level any job asks for, which under-reports coverage rather
    // than over-reporting it — and a hidden shortfall is the worse error.
    [SkippableFact]
    public async Task TheBarIsTheHighestLevelAnyJobDemands()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        await PositionAsync(
            "Junior Engineer", _engineeringId, headcount: 1, cloud, SkillProficiency.Working);

        await PositionAsync(
            "Principal Engineer", _engineeringId, headcount: 1, cloud, SkillProficiency.Expert);

        // Ada clears Working but not Expert.
        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(cloud, SkillProficiency.Working)]);

        SkillGap gap = Assert.Single(
            await Skills(provider).GapAsync(Viewer.Everything, new SkillGapQuery()));

        Assert.Equal(SkillProficiency.Expert, gap.RequiredProficiency);
        Assert.Equal(2, gap.RequiredCount);
        Assert.Equal(0, gap.AvailableCount);
    }

    // A skill nobody's job asks for is not a gap, however few people have it.
    [SkippableFact]
    public async Task ASkillNoPositionRequiresIsNotInTheGapList()
    {
        ServiceProvider provider = await ArrangeAsync();

        await SkillAsync(provider, "Fortran");

        Assert.Empty(await Skills(provider).GapAsync(Viewer.Everything, new SkillGapQuery()));
    }

    // Filtered to a department, so the figure is about the jobs in it.
    [SkippableFact]
    public async Task TheGapCanBeNarrowedToOneDepartment()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");
        Guid selling = await SkillAsync(provider, "Consultative Selling", SkillCategory.Domain);

        await PositionAsync(
            "Platform Engineer", _engineeringId, headcount: 2, cloud, SkillProficiency.Working);

        await PositionAsync(
            "Account Executive", _salesId, headcount: 3, selling, SkillProficiency.Working);

        IReadOnlyList<SkillGap> engineering = await Skills(provider).GapAsync(
            Viewer.Everything, new SkillGapQuery { DepartmentId = _engineeringId });

        Assert.Equal("Cloud Architecture", Assert.Single(engineering).Skill);
    }

    // Desirable requirements are excluded on request: a gap in an essential skill is a
    // hiring problem, a gap in a desirable one is a training plan.
    [SkippableFact]
    public async Task DesirableRequirementsCanBeExcluded()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");
        Guid welsh = await SkillAsync(provider, "Welsh", SkillCategory.Communication);

        await PositionAsync(
            "Platform Engineer", _engineeringId, headcount: 2, cloud, SkillProficiency.Working);

        await PositionAsync(
            "Support Engineer", _engineeringId, headcount: 1, welsh, SkillProficiency.Working,
            essential: false);

        Assert.Equal(
            2,
            (await Skills(provider).GapAsync(Viewer.Everything, new SkillGapQuery())).Count);

        SkillGap essential = Assert.Single(await Skills(provider).GapAsync(
            Viewer.Everything, new SkillGapQuery { EssentialOnly = true }));

        Assert.Equal("Cloud Architecture", essential.Skill);
    }

    // Worst coverage first, which is the order somebody acts in.
    [SkippableFact]
    public async Task TheGapListPutsTheWorstCoverageFirst()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid covered = await SkillAsync(provider, "Agile");
        Guid short_ = await SkillAsync(provider, "Data Science");

        await PositionAsync(
            "Delivery Lead", _engineeringId, headcount: 1, covered, SkillProficiency.Working);

        await PositionAsync(
            "Data Scientist", _engineeringId, headcount: 4, short_, SkillProficiency.Working);

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _adaId, [Holds(covered, SkillProficiency.Expert)]);

        IReadOnlyList<SkillGap> gaps =
            await Skills(provider).GapAsync(Viewer.Everything, new SkillGapQuery());

        Assert.Equal("Data Science", gaps[0].Skill);
        Assert.Equal("Agile", gaps[1].Skill);
    }

    // A company-wide shortfall is arithmetic over people a department-scoped manager
    // cannot read, so their figure is their own departments'. Ben holds the skill and
    // is in Engineering; the Sales-scoped viewer must not count him.
    [SkippableFact]
    public async Task TheGapIsNarrowedToTheViewersReach()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        await PositionAsync(
            "Platform Engineer", _engineeringId, headcount: 2, cloud, SkillProficiency.Working);

        await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything, _benId, [Holds(cloud, SkillProficiency.Expert)]);

        SkillGap everyone = Assert.Single(
            await Skills(provider).GapAsync(Viewer.Everything, new SkillGapQuery()));

        Assert.Equal(1, everyone.AvailableCount);

        SkillGap sales = Assert.Single(await Skills(provider).GapAsync(
            Viewer.Of(DataScope.Departments([_salesId]), _salesPersonId), new SkillGapQuery()));

        Assert.Equal(0, sales.AvailableCount);
        Assert.Equal(2, sales.GapCount);
    }

    // ── reach ───────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnEmployeeCannotReadOrWriteAColleaguesSkills()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        Viewer them = Viewer.Themselves(_adaId);

        Assert.Null(await Skills(provider).ForEmployeeAsync(them, _benId));

        Assert.Equal(
            SkillOutcome.EmployeeNotFound,
            (await Skills(provider).SaveForEmployeeAsync(
                them, _benId, [Holds(cloud, SkillProficiency.Expert)])).Outcome);
    }

    [SkippableFact]
    public async Task AnEmployeeCanReadAndWriteTheirOwnSkills()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid cloud = await SkillAsync(provider, "Cloud Architecture");

        Viewer them = Viewer.Themselves(_adaId);

        Assert.True((await Skills(provider).SaveForEmployeeAsync(
            them, _adaId, [Holds(cloud, SkillProficiency.Practitioner)])).Succeeded);

        Assert.Single((await Skills(provider).ForEmployeeAsync(them, _adaId))!);
    }

    private static EmployeeSkillRequest Holds(
        Guid skillId,
        SkillProficiency proficiency,
        string? assessedOn = "2026-02-01") => new()
        {
            SkillId = skillId,
            Proficiency = proficiency,
            LastAssessedOn = assessedOn is null ? null : DateOnly.Parse(assessedOn),
        };
}
