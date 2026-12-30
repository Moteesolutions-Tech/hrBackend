using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Motee.Domain.Authorization;
using Motee.Domain.Checklists;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Relations;
using Motee.Domain.Settings;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// Whose grievances, disciplinaries and onboarding checklist somebody may reach.
//
// At the API layer deliberately, because the mistake lives in the controller rather
// than in the service: all five routes carried a [RequiresPermission] and nothing else,
// and a permission says the caller may read grievances, not whose.
//
// Cara here is a Line Manager, which is not a contrived level. All three of these keys
// sit in DefaultAccessLevels.PersonScoped, so a line manager is granted them at
// DirectReports scope by design — the scope was simply never consulted. That made every
// employee's grievance file readable by any line manager who changed the id in the URL,
// and let them tick off or untick somebody else's onboarding tasks.
//
// The write side matters as much as the read. A refused tick that still saved the row
// would leave the screen saying no and the database saying yes, so the two write cases
// below check the table and not just the status code.
[Collection(PostgresCollection.Name)]
public class EmployeeRecordRouteReachTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _caraUserId;
    private Guid _caraId;

    // Bola reports to Cara. Dele does not.
    private Guid _bolaId;
    private Guid _deleId;

    private Guid _taskId;

    // ── reading ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AManagerReadsTheirOwnReportsGrievances()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employees/{_bolaId:D}/grievances");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        JsonElement data = await DataAsync(response);

        Assert.Equal(1, data.GetProperty("items").GetArrayLength());
    }

    // The leak. Dele is nobody's business of Cara's, and the grievance names what it
    // was raised about.
    [SkippableFact]
    public async Task AManagerCannotReadAStrangersGrievances()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employees/{_deleId:D}/grievances");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        string body = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("pay review", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ERC-", body, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AManagerCannotReadAStrangersDisciplinaries()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employees/{_deleId:D}/disciplinaries");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [SkippableFact]
    public async Task AManagerReadsTheirOwnReportsChecklist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employee-checklist/employees/{_bolaId:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [SkippableFact]
    public async Task AManagerCannotReadAStrangersChecklist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employee-checklist/employees/{_deleId:D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ── writing ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AManagerTicksOffTheirOwnReportsTask()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PostAsJsonAsync(
            $"/api/v1/employee-checklist/employees/{_bolaId:D}/tasks/{_taskId:D}",
            new { });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await CompletionsAsync(_bolaId));
    }

    [SkippableFact]
    public async Task AManagerCannotTickOffAStrangersTask()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PostAsJsonAsync(
            $"/api/v1/employee-checklist/employees/{_deleId:D}/tasks/{_taskId:D}",
            new { });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        // Refused, and nothing written.
        Assert.Equal(0, await CompletionsAsync(_deleId));
    }

    [SkippableFact]
    public async Task AManagerCannotUntickAStrangersTask()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        await TickAsync(_deleId);

        HttpResponseMessage response = await api.CreateClient().DeleteAsync(
            $"/api/v1/employee-checklist/employees/{_deleId:D}/tasks/{_taskId:D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        // And the completion survives the refusal.
        Assert.Equal(1, await CompletionsAsync(_deleId));
    }

    // ── what narrowing must not take away ───────────────────────────────────

    // A manager's own record is inside DirectReports scope, which is how they reach the
    // list they work from — themselves included.
    [SkippableFact]
    public async Task AManagerStillReadsTheirOwnChecklist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employee-checklist/employees/{_caraId:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // And the /me route, which needs no module grant at all.
    [SkippableFact]
    public async Task TheMineRouteIsUntouched()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync("/api/v1/employee-checklist/me");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        JsonElement data = await DataAsync(response);

        Assert.Equal(
            _caraId,
            data.GetProperty("hire").GetProperty("employeeId").GetGuid());
    }

    // Company-wide scope reaches everybody, so the narrowing cannot have been written
    // as a flat refusal.
    [SkippableFact]
    public async Task CompanyWideScopeReachesAStranger()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync(DataScopeKind.All);

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employees/{_deleId:D}/grievances");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, (await DataAsync(response)).GetProperty("items").GetArrayLength());
    }

    [SkippableFact]
    public async Task AnEmployeeWhoDoesNotExistIsNotFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync(DataScopeKind.All);

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/employee-checklist/employees/{Guid.NewGuid():D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    // The scope is a parameter so one test can give Cara the whole company.
    private async Task<ApiFactory> ArrangeAsync(
        DataScopeKind scope = DataScopeKind.DirectReports)
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _caraUserId = Guid.NewGuid();
        _caraId = Guid.NewGuid();
        _bolaId = Guid.NewGuid();
        _deleId = Guid.NewGuid();
        _taskId = Guid.NewGuid();

        Guid departmentId = Guid.NewGuid();
        Guid levelId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,

                // The checklist module sits behind the "onboarding" feature, which is
                // off until a company turns it on. Without this every checklist route
                // answers 403 before reach is ever consulted, and the leak tests would
                // pass for the wrong reason.
                Settings = new TenantSettings
                {
                    EnabledModules = [.. FeatureCatalogue.Defaults, "onboarding"],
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

            // A Line Manager holding exactly the three keys these routes ask for. All
            // three are person-scoped by default, so this is the shipped shape of the
            // level rather than one invented for the test.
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
                    .. new[]
                    {
                        "employee.grievances",
                        "employee.disciplinary",
                        "organization.employee-checklist",
                    }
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

            seed.ChecklistItems.Add(new ChecklistItem
            {
                Id = _taskId,
                TenantId = _tenantId,
                Title = "Order a security pass",
                ResponsibleParty = ResponsibleParty.Hr,
                DueDayOffset = 2,
                IsRequired = true,
                IsActive = true,
                Sequence = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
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
            // One grievance each, so a leak shows in the body as well as the status.
            Raise(seed, _bolaId, "ERC-001");
            Raise(seed, _deleId, "ERC-002");

            await seed.SaveChangesAsync();
        }

        return new ApiFactory(fixture.ConnectionString!)
        {
            ActingAs = _caraUserId,
            ActingTenant = _tenantId,

            // What a real token carries. DirectReports reaches nobody without it — the
            // scope is relative to the holder — so leaving it off would make every case
            // below a 404 and the leak tests pass for the wrong reason.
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
            DepartmentId = departmentId,
            ManagerId = managerId,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2026, 1, 15),
        });

    private void Raise(MoteeDbContext seed, Guid subjectId, string caseNumber) =>
        seed.ErCases.Add(new ErCase
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CaseNumber = caseNumber,
            ComplaintType = CaseComplaintType.Grievance,
            SubjectEmployeeId = subjectId,
            Description = "Raised about a pay review that never happened.",
            Stage = CaseStage.Raised,
            RaisedOn = new DateOnly(2026, 6, 1),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    private async Task TickAsync(Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.ChecklistCompletions.Add(new ChecklistCompletion
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            ChecklistItemId = _taskId,
            CompletedOn = new DateOnly(2026, 6, 1),
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task<int> CompletionsAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.ChecklistCompletions
            .CountAsync(row => row.EmployeeId == employeeId);
    }

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        JsonElement envelope = await response.Content.ReadFromJsonAsync<JsonElement>();

        return envelope.GetProperty("data");
    }
}
