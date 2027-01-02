using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Skills;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Skills;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The fields a screen needs to group the company by, on the list rather than only on
// each record.
//
// A screen showing who is where by gender, age band, grade or skill was reading the
// whole list and then fetching every person's record one at a time to fill in four
// columns and a skill list. None of it was new data — the same caller could already read
// every one of those fields on the record, under the same reach rule — so the list was
// answering in N requests what it can answer in one.
//
// Written before the fields went on.
[Collection(PostgresCollection.Name)]
public class EmployeeGroupingFieldsTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _engineeringId;
    private Guid _salesId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();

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

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _engineeringId = await DepartmentAsync(provider, "Engineering", "ENG");
        _salesId = await DepartmentAsync(provider, "Sales", "SAL");

        return provider;
    }

    private static async Task<Guid> DepartmentAsync(
        ServiceProvider provider,
        string name,
        string code)
    {
        DepartmentResult created = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = name, Code = code });

        return created.Department!.Id;
    }

    private static IEmployeeService Employees(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IEmployeeService>();

    private static ISkillService Skills(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<ISkillService>();

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        string firstName,
        Guid departmentId)
    {
        EmployeeResult created = await Employees(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = firstName,
            LastName = "Okafor",
            Email = $"{firstName.ToLowerInvariant()}@acme.com",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            StartDate = new DateOnly(2024, 1, 15),
        });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Employee!.Id;
    }

    // Written straight to the row. Gender, nationality, country and date of birth are
    // entered through the personal-details path rather than at hire, and that path is
    // not what these tests are about.
    private async Task DescribeAsync(
        Guid employeeId,
        string? gender = null,
        string? nationality = null,
        string? country = null,
        DateOnly? dateOfBirth = null,
        string? grade = null,
        string? state = null)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.SingleAsync(
            employee => employee.Id == employeeId);

        row.Gender = gender;
        row.Nationality = nationality;
        row.CountryOfEmployment = country;
        row.DateOfBirth = dateOfBirth;
        row.Grade = grade;
        row.State = state;

        await seed.SaveChangesAsync();
    }

    private static async Task<Guid> SkillAsync(
        ServiceProvider provider,
        string name,
        bool active = true)
    {
        SkillResult created = await Skills(provider).CreateAsync(new SkillRequest
        {
            Name = name,
            Category = SkillCategory.Technical,
            IsActive = active,
        });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Skill!.Id;
    }

    private static async Task GiveAsync(
        ServiceProvider provider,
        Guid employeeId,
        params Guid[] skillIds)
    {
        EmployeeSkillResult saved = await Skills(provider).SaveForEmployeeAsync(
            Viewer.Everything,
            employeeId,
            [.. skillIds.Select(id => new EmployeeSkillRequest { SkillId = id })]);

        Assert.True(saved.Succeeded, saved.Outcome.ToString());
    }

    private static async Task<EmployeeListItemDto> RowAsync(
        ServiceProvider provider,
        Guid employeeId)
    {
        PagedResult<EmployeeListItemDto> listed = await Employees(provider).ListAsync(
            new EmployeeQuery { Scope = DataScope.Everything, PageSize = 200 });

        return Assert.Single(listed.Items, item => item.Id == employeeId);
    }

    // ── the fields themselves ───────────────────────────────────────────────

    [SkippableFact]
    public async Task TheListCarriesWhatAScreenGroupsPeopleBy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await DescribeAsync(
            adaId,
            gender: "female",
            nationality: "Nigerian",
            country: "Nigeria",
            dateOfBirth: new DateOnly(1991, 4, 2),
            grade: "L5");

        await GiveAsync(provider, adaId, await SkillAsync(provider, "Kotlin"));

        EmployeeListItemDto row = await RowAsync(provider, adaId);

        Assert.Equal("female", row.Gender);
        Assert.Equal("Nigerian", row.Nationality);
        Assert.Equal("Nigeria", row.CountryOfEmployment);
        Assert.Equal(new DateOnly(1991, 4, 2), row.DateOfBirth);
        Assert.Equal("L5", row.Grade);
        Assert.Equal(["Kotlin"], row.Skills);
    }

    // The token as it was stored, not a label. A client matching on "female" should not
    // have to know about "Female" as well — see Genders.
    [SkippableFact]
    public async Task GenderComesBackAsTheTokenItIsStoredAs()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await DescribeAsync(adaId, gender: "non_binary");

        Assert.Equal("non_binary", (await RowAsync(provider, adaId)).Gender);
    }

    // The date, not an age: an age read today is wrong tomorrow, and which bands a
    // screen draws is the screen's own question.
    [SkippableFact]
    public async Task TheDateOfBirthIsSentRatherThanAnAge()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await DescribeAsync(adaId, dateOfBirth: new DateOnly(1978, 12, 31));

        Assert.Equal(new DateOnly(1978, 12, 31), (await RowAsync(provider, adaId)).DateOfBirth);
    }

    [SkippableFact]
    public async Task SomebodyWithNothingRecordedComesBackEmptyRatherThanAbsent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeListItemDto row = await RowAsync(
            provider, await HireAsync(provider, "Ada", _engineeringId));

        Assert.Null(row.Gender);
        Assert.Null(row.Nationality);
        Assert.Null(row.CountryOfEmployment);
        Assert.Null(row.DateOfBirth);
        Assert.Null(row.Grade);

        // Empty, never null: "nothing recorded" and "not sent" must not look the same.
        Assert.Empty(row.Skills);
    }

    // ── skills ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task SkillsComeBackByNameInOneOrder()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await GiveAsync(
            provider,
            adaId,
            await SkillAsync(provider, "Terraform"),
            await SkillAsync(provider, "Go"),
            await SkillAsync(provider, "PostgreSQL"));

        Assert.Equal(["Go", "PostgreSQL", "Terraform"], (await RowAsync(provider, adaId)).Skills);
    }

    // The read on one person's skills does not hide retired ones either. A skill the
    // company has stopped asking for is still one this person holds, and two reads
    // disagreeing about whether they hold it is the bug that is worth preventing.
    [SkippableFact]
    public async Task ARetiredSkillStillShowsAgainstThePersonHoldingIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await GiveAsync(provider, adaId, await SkillAsync(provider, "Flash", active: false));

        Assert.Equal(["Flash"], (await RowAsync(provider, adaId)).Skills);

        IReadOnlyList<EmployeeSkillDto>? onTheRecord =
            await Skills(provider).ForEmployeeAsync(Viewer.Everything, adaId);

        Assert.Equal(
            (await RowAsync(provider, adaId)).Skills,
            [.. onTheRecord!.Select(skill => skill.Skill)]);
    }

    [SkippableFact]
    public async Task TakingASkillOffSomebodyTakesItOffTheirRow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid go = await SkillAsync(provider, "Go");
        Guid rust = await SkillAsync(provider, "Rust");

        await GiveAsync(provider, adaId, go, rust);
        Assert.Equal(["Go", "Rust"], (await RowAsync(provider, adaId)).Skills);

        await GiveAsync(provider, adaId, go);
        Assert.Equal(["Go"], (await RowAsync(provider, adaId)).Skills);
    }

    // The skills are read in a second query keyed on the rows coming back, so the one
    // thing that could go wrong is handing somebody else's list to the wrong person.
    [SkippableFact]
    public async Task EverybodyGetsTheirOwnSkillsAndNobodyElsesAcrossAPage()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);
        Guid chidiId = await HireAsync(provider, "Chidi", _salesId);

        Guid go = await SkillAsync(provider, "Go");
        Guid rust = await SkillAsync(provider, "Rust");

        await GiveAsync(provider, adaId, go);
        await GiveAsync(provider, benId, go, rust);
        // Chidi holds none.

        PagedResult<EmployeeListItemDto> first = await Employees(provider).ListAsync(
            new EmployeeQuery { Scope = DataScope.Everything, Page = 1, PageSize = 2 });

        PagedResult<EmployeeListItemDto> second = await Employees(provider).ListAsync(
            new EmployeeQuery { Scope = DataScope.Everything, Page = 2, PageSize = 2 });

        List<EmployeeListItemDto> both = [.. first.Items, .. second.Items];

        Assert.Equal(["Go"], Assert.Single(both, row => row.Id == adaId).Skills);
        Assert.Equal(["Go", "Rust"], Assert.Single(both, row => row.Id == benId).Skills);
        Assert.Empty(Assert.Single(both, row => row.Id == chidiId).Skills);
    }

    // ── who the caller can see ──────────────────────────────────────────────

    [SkippableFact]
    public async Task AScopedCallerGetsTheseFieldsForTheirOwnPeopleOnly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);

        await DescribeAsync(adaId, grade: "L5");
        await DescribeAsync(benId, grade: "L7");

        await GiveAsync(provider, adaId, await SkillAsync(provider, "Go"));
        await GiveAsync(provider, benId, await SkillAsync(provider, "Negotiation"));

        PagedResult<EmployeeListItemDto> listed = await Employees(provider).ListAsync(
            new EmployeeQuery
            {
                Scope = DataScope.Departments(_engineeringId),
                PageSize = 200,
            });

        EmployeeListItemDto ada = Assert.Single(listed.Items);

        Assert.Equal(adaId, ada.Id);
        Assert.Equal("L5", ada.Grade);
        Assert.Equal(["Go"], ada.Skills);
    }

    // ── the unpaged read ────────────────────────────────────────────────────

    // Same DTO, so it has to mean the same thing whichever read produced it. The report
    // rows come through here.
    [SkippableFact]
    public async Task TheUnpagedReadCarriesTheSameFields()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await DescribeAsync(
            adaId,
            gender: "female",
            nationality: "Nigerian",
            country: "Nigeria",
            dateOfBirth: new DateOnly(1991, 4, 2),
            grade: "L5");

        await GiveAsync(provider, adaId, await SkillAsync(provider, "Kotlin"));

        IReadOnlyList<EmployeeListItemDto> exported = await Employees(provider).ExportAsync(
            new EmployeeQuery { Scope = DataScope.Everything });

        EmployeeListItemDto ada = Assert.Single(exported);

        Assert.Equal("female", ada.Gender);
        Assert.Equal("Nigerian", ada.Nationality);
        Assert.Equal("Nigeria", ada.CountryOfEmployment);
        Assert.Equal(new DateOnly(1991, 4, 2), ada.DateOfBirth);
        Assert.Equal("L5", ada.Grade);
        Assert.Equal(["Kotlin"], ada.Skills);
    }

    // Grade was already on the record and on the hire request, and was the one of these
    // the list could have carried all along.
    [SkippableFact]
    public async Task GradeSetAtHiringIsOnTheRowWithoutASecondWrite()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeResult created = await Employees(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            JobTitle = "Engineer",
            DepartmentId = _engineeringId,
            EmploymentType = EmploymentType.FullTime,
            Grade = "M3",
        });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        Assert.Equal("M3", (await RowAsync(provider, created.Employee!.Id)).Grade);
    }

    // The state or region, for the same reason as the five above: a screen grouping the
    // company by where people are was reading every record one at a time to get it.
    //
    // State rather than city, at the frontend's asking — a city is typed freehand and
    // "Lagos", "lagos" and "Ikeja, Lagos" are three groups of one, while a state is a
    // short list people pick from.
    [SkippableFact]
    public async Task TheStateIsOnTheRow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await DescribeAsync(adaId, state: "Lagos");

        Assert.Equal("Lagos", (await RowAsync(provider, adaId)).State);
    }

    [SkippableFact]
    public async Task AndIsNullWhenNobodyHasRecordedOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        Assert.Null((await RowAsync(provider, adaId)).State);
    }
}
