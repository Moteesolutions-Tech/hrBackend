using System.Net;
using System.Net.Http.Json;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Settings;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// Writing one employee by their id.
//
// The reads were narrowed; the writes were not. [RequiresPermission] says a caller may
// edit *an* employee — it never said which one — so a Line Manager granted Edit over
// their direct reports could change anybody in the company by putting their id in the
// URL: a job title, a department, who they report to, their photo, their status, or
// the record itself.
//
// Cara is a Line Manager with Edit at DirectReports scope. Bola reports to her and is
// hers to edit. Dele reports to nobody and is the one every request below must be
// refused for — with a 404 rather than a 403, because telling somebody a record exists
// but is not theirs is itself a disclosure.
//
// Written before the fix.
[Collection(PostgresCollection.Name)]
public class EmployeeWriteReachTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _caraUserId;
    private Guid _caraId;
    private Guid _bolaId;
    private Guid _deleId;
    private Guid _departmentId;

    // ── the writes ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AManagerCannotEditSomebodyOutsideTheirTeam()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .PutAsJsonAsync(
                $"/api/v1/employees/{_deleId:D}", Form("Head of Everything", "Dele"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        // Refused, and nothing written — the fault was that it went through.
        Assert.Equal("Engineer", await JobTitleAsync(_deleId));
    }

    [SkippableFact]
    public async Task AManagerCanStillEditTheirOwnReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .PutAsJsonAsync($"/api/v1/employees/{_bolaId:D}", Form("Senior Engineer", "Bola"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Senior Engineer", await JobTitleAsync(_bolaId));
    }

    // ── their own record ────────────────────────────────────────────────────

    // Reported as B20. EmployeeReach counts a manager as one of their own direct reports,
    // which is right for the list they work from and wrong for every write that uses it:
    // Cara could promote herself by putting her own id in the URL.
    //
    // It was never only managers. SelfServicePolicy grants organization.employees Edit at
    // Self scope to every signed-in employee, and Self reaches self, so anybody with an
    // account could rewrite their own job title, grade, manager, start date and status.
    //
    // The client's rule is that employees ask and HR approves. That path exists — a
    // profile change request against the same field — so this closes a back door rather
    // than taking the ability away.
    //
    // 403 rather than the 404 the other refusals give: there is nothing to conceal from
    // somebody about their own record, and the useful answer is which door to use.
    [SkippableFact]
    public async Task AManagerCannotEditTheirOwnRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .PutAsJsonAsync($"/api/v1/employees/{_caraId:D}", Form("Head of Everything", "Cara"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Engineer", await JobTitleAsync(_caraId));
    }

    [SkippableFact]
    public async Task AManagerCannotChangeTheirOwnStatus()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PostAsJsonAsync(
            $"/api/v1/employees/{_caraId:D}/status",
            new { status = nameof(EmployeeStatus.Inactive) });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(EmployeeStatus.Active, await StatusAsync(_caraId));
    }

    [SkippableFact]
    public async Task AManagerCannotDeleteTheirOwnRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .DeleteAsync($"/api/v1/employees/{_caraId:D}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(EmployeeStatus.Active, await StatusAsync(_caraId));
    }

    // The photo has no self-service route on purpose: an employee changing their own
    // raises a change request that somebody approves. Without this, Self scope walked
    // straight past that and set it directly.
    [SkippableFact]
    public async Task AManagerCannotSetTheirOwnPhoto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PutAsJsonAsync(
            $"/api/v1/employees/{_caraId:D}/avatar", new { fileId = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [SkippableFact]
    public async Task AManagerCannotRemoveTheirOwnPhoto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .DeleteAsync($"/api/v1/employees/{_caraId:D}/avatar");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // The exception, and the reason the rule is written against company-wide reach rather
    // than against being a manager. HR edits everybody, themselves included, and a company
    // whose only owner could not fix their own start date would be worse off than before.
    [SkippableFact]
    public async Task SomebodyWhoReachesTheWholeCompanyCanEditTheirOwnRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync(DataScopeKind.All);

        HttpResponseMessage response = await api.CreateClient()
            .PutAsJsonAsync($"/api/v1/employees/{_caraId:D}", Form("Head of People", "Cara"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Head of People", await JobTitleAsync(_caraId));
    }

    // Reading is untouched. A manager needs their own row in the list they work from, and
    // the fault was never about what they can see.
    [SkippableFact]
    public async Task AManagerCanStillReadTheirOwnRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employees/{_caraId:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [SkippableFact]
    public async Task AManagerCannotChangeSomebodyElsesStatus()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PostAsJsonAsync(
            $"/api/v1/employees/{_deleId:D}/status",
            new { status = nameof(EmployeeStatus.Inactive) });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(EmployeeStatus.Active, await StatusAsync(_deleId));
    }

    [SkippableFact]
    public async Task AManagerCannotDeleteSomebodyElse()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .DeleteAsync($"/api/v1/employees/{_deleId:D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(EmployeeStatus.Active, await StatusAsync(_deleId));
    }

    [SkippableFact]
    public async Task AManagerCannotRestoreSomebodyElse()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        await SetStatusAsync(_deleId, EmployeeStatus.Deleted);

        HttpResponseMessage response = await api.CreateClient()
            .PostAsync($"/api/v1/employees/{_deleId:D}/restore", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(EmployeeStatus.Deleted, await StatusAsync(_deleId));
    }

    // Restore has to keep working for somebody the manager does reach, which is the
    // reason the check asks the register rather than filtering the list of the living:
    // a deleted row is not on that list, so a check built from it would refuse the one
    // row this endpoint exists for.
    [SkippableFact]
    public async Task AManagerCanStillRestoreTheirOwnReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        await SetStatusAsync(_bolaId, EmployeeStatus.Deleted);

        HttpResponseMessage response = await api.CreateClient()
            .PostAsync($"/api/v1/employees/{_bolaId:D}/restore", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(EmployeeStatus.Deleted, await StatusAsync(_bolaId));
    }

    [SkippableFact]
    public async Task AManagerCannotSetSomebodyElsesPhoto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PutAsJsonAsync(
            $"/api/v1/employees/{_deleId:D}/avatar",
            new { fileId = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [SkippableFact]
    public async Task AManagerCannotRemoveSomebodyElsesPhoto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .DeleteAsync($"/api/v1/employees/{_deleId:D}/avatar");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [SkippableFact]
    public async Task AManagerCannotRevokeSomebodyElsesInvitation()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .DeleteAsync($"/api/v1/employees/{_deleId:D}/invitation");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ── health data ─────────────────────────────────────────────────────────
    //
    // Found while closing the writes and worth more than any of them. The medical
    // endpoint is permissioned by a module of its own, which says this caller may read
    // health data — it does not say whose.

    [SkippableFact]
    public async Task AManagerWithMedicalAccessCannotReadSomebodyElsesHealthData()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employees/{_deleId:D}/medical");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(
            "Penicillin",
            await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task AManagerWithMedicalAccessCanStillReadTheirOwnReports()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employees/{_bolaId:D}/medical");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    // The scope is a parameter so one test can give Cara the whole company: somebody who
    // may edit everybody may edit themselves, and the own-record rule must not lock an
    // owner out of their own record.
    private async Task<ApiFactory> ArrangeAsync(
        DataScopeKind scope = DataScopeKind.DirectReports)
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _caraUserId = Guid.NewGuid();
        _caraId = Guid.NewGuid();
        _bolaId = Guid.NewGuid();
        _deleId = Guid.NewGuid();

        _departmentId = Guid.NewGuid();

        Guid departmentId = _departmentId;
        Guid levelId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,

                // Every feature on, so a refusal can only come from the permission
                // layer rather than from a module being switched off.
                Settings = new TenantSettings
                {
                    EnabledModules = [.. FeatureCatalogue.All.Select(feature => feature.Id)],
                },
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Departments.Add(new Department
            {
                Id = departmentId,
                TenantId = _tenantId,
                Name = "Engineering",
                Code = "ENG",
            });

            Add(seed, _caraId, "Cara", departmentId);

            seed.Users.Add(new ApplicationUser
            {
                Id = _caraUserId,
                FirstName = "Cara",
                LastName = "Okafor",
                Email = "cara@acme.com",
                UserName = "cara@acme.com",
                NormalizedEmail = "CARA@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.TenantMemberships.Add(new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = _caraUserId,
                TenantId = _tenantId,
                EmployeeId = _caraId,
                Status = MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // A Line Manager: the employees module and health data, both over their own
            // direct reports and nobody else.
            seed.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = "Line Manager",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = new DataScope { Kind = scope },
                Permissions =
                [
                    .. new[] { "organization.employees", "employee.medical" }
                        .Select(module => new ModulePermission
                        {
                            Module = module,
                            Access = true,
                            Actions =
                            [
                                PermissionAction.View,
                                PermissionAction.Create,
                                PermissionAction.Edit,
                                PermissionAction.Delete,
                            ],
                        }),
                ],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = _caraUserId,
                AccessLevelId = levelId,
                AssignedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        // A second save: these point at Cara by foreign key, and EF orders inserts
        // within one SaveChanges by its own graph walk.
        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Add(seed, _bolaId, "Bola", departmentId, managerId: _caraId);
            Add(seed, _deleId, "Dele", departmentId);

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            // Something identifying, so a leak shows up in the body as well as in the
            // status code.
            seed.EmployeeMedical.Add(new EmployeeMedical
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = _deleId,
                Allergies = "Penicillin",
            });

            await seed.SaveChangesAsync();
        }

        return new ApiFactory(fixture.ConnectionString!)
        {
            ActingAs = _caraUserId,
            ActingTenant = _tenantId,
            ActingEmployee = _caraId,
        };
    }

    private void Add(
        MoteeDbContext seed,
        Guid employeeId,
        string first,
        Guid departmentId,
        Guid? managerId = null) =>
        seed.Employees.Add(new Employee
        {
            Id = employeeId,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            ManagerId = managerId,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2022, 1, 10),
        });

    // A payload the validator accepts, so a refusal can only have come from the reach
    // check. With an invalid body these tests would pass on a 400 and prove nothing.
    private object Form(string jobTitle, string first) => new
    {
        firstName = first,
        lastName = "Okafor",
        email = $"{first.ToLowerInvariant()}@acme.com",
        phone = "08012345678",
        jobTitle,
        departmentId = _departmentId,
        employmentType = nameof(EmploymentType.FullTime),
        status = nameof(EmployeeStatus.Active),
        startDate = "2022-01-10",
    };

    private async Task<string?> JobTitleAsync(Guid employeeId)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return context.Employees.Single(employee => employee.Id == employeeId).JobTitle;
    }

    private async Task<EmployeeStatus> StatusAsync(Guid employeeId)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return context.Employees.Single(employee => employee.Id == employeeId).Status;
    }

    private async Task SetStatusAsync(Guid employeeId, EmployeeStatus status)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        context.Employees.Single(employee => employee.Id == employeeId).Status = status;

        await context.SaveChangesAsync();
    }
}
