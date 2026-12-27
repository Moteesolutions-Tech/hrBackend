using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// What somebody is paid is gated by employee.pay, and the invite form carries a salary
// field — so the endpoint's own permission cannot express the rule. organization.employees
// is held by HrManager, LineManager and Recruiter; employee.pay is not held by any of
// them. Inviting somebody was therefore a way to write a salary without the permission
// that exists for exactly that, and then read it back out of the audit trail.
//
// The same shape as the medical block on the manual employee form, and checked the same
// way.
[Collection(PostgresCollection.Name)]
public class PayAtIntakeTests(PostgresFixture fixture)
{
    private Guid _tenantId;

    [SkippableFact]
    public async Task InvitingWithASalaryNeedsThePayPermission()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid recruiterId = Guid.NewGuid();
        await GrantAsync(recruiterId, pay: false);
        owned.ActingAs = recruiterId;

        HttpResponseMessage response = await owned.CreateClient()
            .PostAsJsonAsync("/api/v1/employees/invite", Body(departmentId, salary: 4_500_000m));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        Assert.Contains(
            "permission to record what an employee is paid",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    // The same account, the same form, no salary on it. The gate is about the field, not
    // about who may invite — a recruiter still hires.
    [SkippableFact]
    public async Task TheSameAccountInvitesFreelyWithoutOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid recruiterId = Guid.NewGuid();
        await GrantAsync(recruiterId, pay: false);
        owned.ActingAs = recruiterId;

        HttpResponseMessage response = await owned.CreateClient()
            .PostAsJsonAsync("/api/v1/employees/invite", Body(departmentId, salary: null));

        Assert.True(
            response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");
    }

    // And somebody who does hold it gets the salary through, so the refusal above is
    // about the permission rather than about the route having broken.
    [SkippableFact]
    public async Task HoldingThePayPermissionGetsTheSalaryThrough()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        HttpResponseMessage response = await owned.CreateClient()
            .PostAsJsonAsync("/api/v1/employees/invite", Body(departmentId, salary: 4_500_000m));

        Assert.True(
            response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");
    }

    // The figure arrives with its period and lands as the first entry in their pay
    // history, not only on the employee row.
    //
    // The column was write-only: set here and at hire, in no DTO, read by nothing, and
    // stored with no period beside it — so "450,000" was a number nobody could act on
    // while the reports column that shows pay is headed "Annual Salary".
    [SkippableFact]
    public async Task TheSalaryAtIntakeStartsTheirPayHistoryWithItsPeriod()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/invite",
            Body(departmentId, salary: 450_000m, period: "monthly"));

        Assert.True(
            response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Motee.Domain.Compensation.SalaryChange opening =
            Assert.Single(await read.SalaryChanges.ToListAsync());

        Assert.Equal(450_000m, opening.NewAmount);
        Assert.Equal(Motee.Domain.Compensation.SalaryPeriod.Monthly, opening.Period);
        Assert.Equal("NGN", opening.Currency);
        Assert.Equal(Motee.Domain.Compensation.SalaryChangeType.Starting, opening.ChangeType);

        // Approved on arrival and with no chain: the offer was the decision, and
        // leaving it pending would hide the figure the company just hired somebody on.
        Assert.Equal(Motee.Domain.Compensation.SalaryChangeStatus.Approved, opening.Status);
        Assert.Null(opening.ApprovalInstanceId);

        // Their start date, not the day HR typed it in.
        Assert.Equal(new DateOnly(2027, 9, 1), opening.EffectiveDate);
    }

    // Left out, it arrives at a year's pay — the invite form's own default. Stated here
    // so the fallback is a decision somebody made rather than whatever the enum's first
    // member happens to be.
    [SkippableFact]
    public async Task ASalaryWithNoPeriodIsAYearsPay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/invite", Body(departmentId, salary: 6_000_000m, period: null));

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            Motee.Domain.Compensation.SalaryPeriod.Yearly,
            (await read.SalaryChanges.ToListAsync()).Single().Period);
    }

    // The third door into an employee record, and the one that would have lost the most.
    //
    // A file of two hundred people carries two hundred salaries, and the import row had
    // no field for any of them — so every figure HR typed into the spreadsheet would
    // have been dropped while the response said "200 imported".
    [SkippableFact]
    public async Task TheImportCarriesEachRowsSalaryIntoItsHistory()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/import",
            new
            {
                rows = new[]
                {
                    ImportRow(departmentId, 450_000m, "monthly"),
                    ImportRow(departmentId, 6_000_000m, null),
                },
                sendInvitations = false,
            });

        Assert.True(
            response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        List<Motee.Domain.Compensation.SalaryChange> pay =
            await read.SalaryChanges.ToListAsync();

        Assert.Equal(2, pay.Count);

        Assert.Equal(
            Motee.Domain.Compensation.SalaryPeriod.Monthly,
            pay.Single(row => row.NewAmount == 450_000m).Period);

        // No period in the file means a year's pay, the same default as the other two
        // doors.
        Assert.Equal(
            Motee.Domain.Compensation.SalaryPeriod.Yearly,
            pay.Single(row => row.NewAmount == 6_000_000m).Period);

        // The row's own start date, not the day the file was uploaded.
        Assert.All(pay, row => Assert.Equal(new DateOnly(2027, 9, 1), row.EffectiveDate));
    }

    // Refused, not imported-with-the-salaries-stripped. The whole point of the gate is
    // that somebody notices.
    [SkippableFact]
    public async Task AnImportCarryingSalariesNeedsThePayPermission()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid recruiterId = Guid.NewGuid();
        await GrantAsync(recruiterId, pay: false);
        owned.ActingAs = recruiterId;

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/import",
            new
            {
                rows = new[] { ImportRow(departmentId, 450_000m, "monthly") },
                sendInvitations = false,
            });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        // And nothing was written, so the refusal is the whole outcome.
        Assert.Empty(await read.SalaryChanges.ToListAsync());
        Assert.Empty(await read.Employees.ToListAsync());
    }

    // The same file without a salary column goes through: the gate is about the field,
    // not about who may import.
    [SkippableFact]
    public async Task TheSameAccountImportsFreelyWithoutSalaries()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid recruiterId = Guid.NewGuid();
        await GrantAsync(recruiterId, pay: false);
        owned.ActingAs = recruiterId;

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/import",
            new
            {
                rows = new[] { ImportRow(departmentId, null, null) },
                sendInvitations = false,
            });

        Assert.True(
            response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");
    }

    // Existing staff carry two different dates, and the salary follows the later one.
    //
    // Somebody who joined in 2022 and was last raised in January 2026 is on a salary
    // that started in 2026. Dating it from 2022 would put four years of pay history on
    // a figure they were never on — which reads as fact, with nothing marking it as a
    // guess.
    [SkippableFact]
    public async Task ASalaryThatBeganAfterTheyJoinedIsDatedFromWhenItBegan()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/import",
            new
            {
                rows = new[]
                {
                    ImportRow(
                        departmentId,
                        450_000m,
                        "monthly",
                        startDate: "2022-03-14",
                        effectiveFrom: "2026-01-01"),
                },
                sendInvitations = false,
            });

        Assert.True(
            response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Motee.Domain.Compensation.SalaryChange opening =
            Assert.Single(await read.SalaryChanges.ToListAsync());

        Assert.Equal(new DateOnly(2026, 1, 1), opening.EffectiveDate);

        // And they still joined in 2022 — the two dates are different facts, and the
        // salary date must not overwrite the employment one.
        Assert.Equal(
            new DateOnly(2022, 3, 14),
            (await read.Employees.ToListAsync()).Single().StartDate);
    }

    // Blank falls back to the start date, so the ordinary row carries one answer.
    [SkippableFact]
    public async Task ABlankEffectiveDateFallsBackToTheirStartDate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/import",
            new
            {
                rows = new[] { ImportRow(departmentId, 450_000m, "monthly") },
                sendInvitations = false,
            });

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            new DateOnly(2027, 9, 1),
            (await read.SalaryChanges.ToListAsync()).Single().EffectiveDate);
    }

    // A salary with nothing to anchor it is refused by name, not dated from today.
    //
    // The row is named and the rest of the file still commits, which is the whole point
    // of per-row errors: one undated salary in two hundred should cost a correction to
    // that row, not the upload.
    [SkippableFact]
    public async Task ASalaryWithNeitherDateIsRefusedByRow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/import",
            new
            {
                rows = new[]
                {
                    ImportRow(departmentId, 450_000m, "monthly", startDate: null),
                    ImportRow(departmentId, 600_000m, "monthly"),
                },
                sendInvitations = false,
            });

        Assert.True(
            response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");

        string body = await response.Content.ReadAsStringAsync();

        Assert.Contains("no date for it", body, StringComparison.Ordinal);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        // The good row went in; the undated one did not.
        Assert.Equal(600_000m, (await read.SalaryChanges.ToListAsync()).Single().NewAmount);
        Assert.Single(await read.Employees.ToListAsync());
    }

    // No salary and no date is perfectly ordinary — the rule is about anchoring a
    // figure, not about requiring a start date.
    [SkippableFact]
    public async Task ARowWithNoSalaryNeedsNoDate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/import",
            new
            {
                rows = new[] { ImportRow(departmentId, null, null, startDate: null) },
                sendInvitations = false,
            });

        Assert.True(
            response.IsSuccessStatusCode,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Single(await read.Employees.ToListAsync());
    }

    private static Dictionary<string, object?> ImportRow(
        Guid departmentId,
        decimal? salary,
        string? period,
        string? startDate = "2027-09-01",
        string? effectiveFrom = null)
    {
        Dictionary<string, object?> row = new()
        {
            ["firstName"] = "Ada",
            ["lastName"] = "Okafor",
            ["email"] = $"ada-{Guid.NewGuid():N}@acme.com",
            ["jobTitle"] = "Engineer",

            // By name in a spreadsheet, not by id.
            ["department"] = "Engineering",
            ["employmentType"] = "fullTime",
            ["startingSalary"] = salary,
            ["currency"] = salary is null ? null : "NGN",
        };

        if (startDate is not null)
        {
            row["startDate"] = startDate;
        }

        if (period is not null)
        {
            row["salaryPeriod"] = period;
        }

        // Omitted when blank, the way the workbook sends it.
        if (effectiveFrom is not null)
        {
            row["salaryEffectiveDate"] = effectiveFrom;
        }

        return row;
    }

    // A map rather than an anonymous type, so "no period given" is the field being
    // absent. Sending it as null is a different thing and a different test: the
    // property is a non-nullable enum, and an explicit null is refused rather than
    // defaulted.
    private static Dictionary<string, object?> Body(
        Guid departmentId, decimal? salary, string? period = null)
    {
        Dictionary<string, object?> body = new()
        {
            ["firstName"] = "Ada",
            ["lastName"] = "Okafor",
            ["email"] = $"ada-{Guid.NewGuid():N}@acme.com",
            ["jobTitle"] = "Engineer",
            ["departmentId"] = departmentId,
            ["employmentType"] = nameof(EmploymentType.FullTime),
            ["startDate"] = "2027-09-01",
            ["startingSalary"] = salary,
            ["currency"] = salary is null ? null : "NGN",
        };

        if (period is not null)
        {
            body["salaryPeriod"] = period;
        }

        return body;
    }

    // An account that may add employees, with or without the pay permission beside it.
    // Never the owner, who bypasses every check by design.
    private async Task GrantAsync(Guid userId, bool pay)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid levelId = Guid.NewGuid();

        List<ModulePermission> permissions =
        [
            new ModulePermission
            {
                Module = "organization.employees",
                Access = true,
                Actions = [PermissionAction.View, PermissionAction.Create, PermissionAction.Edit],
            },
        ];

        if (pay)
        {
            permissions.Add(new ModulePermission
            {
                Module = "employee.pay",
                Access = true,
                Actions = [PermissionAction.View, PermissionAction.Create, PermissionAction.Edit],
            });
        }

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = pay ? "Payroll Team" : "Recruiting Team",
            Kind = AccessLevelKind.Custom,
            Status = AccessLevelStatus.Active,
            Scope = new DataScope { Kind = DataScopeKind.All },
            Permissions = permissions,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = "Ngozi",
            LastName = "Staff",
            Email = $"ngozi-{userId:N}@acme.com",
            UserName = $"ngozi-{userId:N}@acme.com",
            NormalizedEmail = $"NGOZI-{userId:N}@ACME.COM",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = levelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task<(ApiFactory Api, Guid DepartmentId, ServiceProvider Provider)> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Chidi",
            LastName = "Okonkwo",
            Email = "chidi@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = CountryCode.Nigeria.Value,
        });

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        DepartmentResult department = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" });

        return (
            new ApiFactory(fixture.ConnectionString!)
            {
                ActingTenant = registration.TenantId,
                ActingEmployee = null,
            },
            department.Department!.Id,
            provider);
    }
}
