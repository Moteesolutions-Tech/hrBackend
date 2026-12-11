using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Exports;
using Motee.Application.Organisation;
using Motee.Application.Reports;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Exports;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Exporting a report as a file.
//
// Most of what is pinned here is one fact: the file a background worker writes holds
// exactly the rows the person who asked for it was allowed to see. By the time it runs
// there is no request and no signed-in user to resolve a permission against, so the
// scope is resolved while the caller is still there and travels on the job row. If that
// round trip broke, a department-scoped manager's emailed spreadsheet would quietly
// contain the whole company, and every screen would still look right.
//
// The rest is that the queue, the retention, the signed link and the listing are the
// ones that already existed — a report export is a second kind of job, not a second
// machine.
[Collection(PostgresCollection.Name)]
public class ReportExportTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _engineeringId;
    private Guid _salesId;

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
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IReportService Reports(ServiceProvider provider) =>
        Resolve<IReportService>(provider);

    private static IExportService Exports(ServiceProvider provider) =>
        Resolve<IExportService>(provider);

    private async Task<Guid> HireAsync(ServiceProvider provider, string first, Guid departmentId) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 10),
        })).Employee!.Id;

    private static Task<ReportExportResult> ExportAsync(
        ServiceProvider provider,
        string dataset,
        IReadOnlyDictionary<string, string?>? filters = null,
        IReadOnlyList<string>? columns = null,
        ReportExportFormat format = ReportExportFormat.Csv) =>
        Reports(provider).ExportAsync(new ReportExportRequest
        {
            Dataset = dataset,
            Filters = filters,
            Columns = columns,
            Format = format,
        });

    // The queue runs inline in tests, so asking for the export finishes it. The service
    // hands out signed links rather than bytes, so the file is read from storage.
    private static async Task<string> ReadCsvAsync(ServiceProvider provider, Guid exportId)
    {
        Guid tenantId = provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId!.Value;
        PostgresFixture.InMemoryFileStorage storage =
            provider.GetRequiredService<PostgresFixture.InMemoryFileStorage>();

        string key = storage.Keys.Single(candidate =>
            candidate.StartsWith($"exports/{tenantId:N}/{exportId:N}/", StringComparison.Ordinal));

        await using Stream content = (await storage.OpenReadAsync(key))!;
        using StreamReader reader = new(content, Encoding.UTF8);

        return await reader.ReadToEndAsync();
    }

    private static string[] LinesOf(string csv) =>
        csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    // The same file as bytes, for a format that is not text.
    private static async Task<(byte[] Bytes, string ContentType)> ReadFileAsync(
        ServiceProvider provider,
        Guid exportId)
    {
        Guid tenantId = provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId!.Value;
        PostgresFixture.InMemoryFileStorage storage =
            provider.GetRequiredService<PostgresFixture.InMemoryFileStorage>();

        string key = storage.Keys.Single(candidate =>
            candidate.StartsWith($"exports/{tenantId:N}/{exportId:N}/", StringComparison.Ordinal));

        await using Stream content = (await storage.OpenReadAsync(key))!;
        using MemoryStream buffer = new();
        await content.CopyToAsync(buffer);

        return (buffer.ToArray(), storage.ContentTypes[key]);
    }

    private static async Task<IXLWorksheet> ReadSheetAsync(
        ServiceProvider provider,
        Guid exportId)
    {
        (byte[] bytes, _) = await ReadFileAsync(provider, exportId);

        return new XLWorkbook(new MemoryStream(bytes)).Worksheets.First();
    }

    // A user holding one custom level, so a scope narrower than the owner's can be
    // tested end to end rather than asserted on in isolation.
    private async Task ActAsync(
        ServiceProvider provider,
        Guid employeeId,
        string handle,
        DataScope scope,
        string module)
    {
        Guid userId = Guid.NewGuid();
        Guid levelId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = handle,
                LastName = "Adeyemi",
                Email = $"{handle}@acme.com",
                NormalizedEmail = $"{handle.ToUpperInvariant()}@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = $"{handle} level",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = scope,
                Permissions =
                [
                    new ModulePermission
                    {
                        Module = module,
                        Access = true,
                        Actions = [PermissionAction.View],
                    },
                ],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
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

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    // ── the job ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AReportExportRunsAndBecomesDownloadable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        ReportExportResult export = await ExportAsync(provider, "employees");

        Assert.True(export.Succeeded, export.Outcome.ToString());

        ExportJobDto finished = (await Exports(provider).GetAsync(export.Job!.Id))!;

        Assert.Equal(ExportStatus.Completed, finished.Status);
        Assert.Equal(2, finished.RowCount);
        Assert.NotNull(finished.ExpiresAt);
    }

    // Named after the dataset rather than "export.csv": somebody downloading three
    // reports in a morning has to be able to tell them apart in a downloads folder.
    [SkippableFact]
    public async Task TheFileIsNamedAfterTheDataset()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportExportResult export = await ExportAsync(provider, "employees");
        ExportJobDto finished = (await Exports(provider).GetAsync(export.Job!.Id))!;

        Assert.StartsWith("employees-", finished.FileName!, StringComparison.Ordinal);
        Assert.EndsWith(".csv", finished.FileName!, StringComparison.Ordinal);
    }

    // Reusing the existing machinery is most of the point, and this is what it buys:
    // a refresh no longer loses the download.
    [SkippableFact]
    public async Task AReportExportIsListedAmongTheCallersOwnExports()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportExportResult export = await ExportAsync(provider, "employees");

        ExportJobDto listed = Assert.Single(await Exports(provider).MineAsync());

        Assert.Equal(export.Job!.Id, listed.Id);

        // Prefixed, so a dataset called "employees" cannot be confused with the
        // employee export, which has a different filters shape entirely.
        Assert.Equal("report:employees", listed.Kind);
    }

    // The two kinds share a queue and a runner, so the branch that tells them apart is
    // worth pinning: both complete, and neither is built as the other.
    [SkippableFact]
    public async Task AnEmployeeExportAndAReportExportBuildDifferentFiles()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ExportJobDto employeeJob = await Exports(provider).RequestEmployeeExportAsync(
            new EmployeeExportFilters { Scope = DataScope.Everything });

        ReportExportResult report = await ExportAsync(provider, "employees", columns: ["fullName"]);

        Assert.Equal(
            ExportStatus.Completed,
            (await Exports(provider).GetAsync(employeeJob.Id))!.Status);

        Assert.Equal(
            ExportStatus.Completed,
            (await Exports(provider).GetAsync(report.Job!.Id))!.Status);

        string employeeCsv = await ReadCsvAsync(provider, employeeJob.Id);
        string reportCsv = await ReadCsvAsync(provider, report.Job!.Id);

        // One column, because the report asked for one. The employee export has its
        // own full set of columns, which is how the two files are told apart.
        Assert.Equal("\"Name\"", LinesOf(reportCsv)[0]);
        Assert.NotEqual(LinesOf(employeeCsv)[0], LinesOf(reportCsv)[0]);
    }

    // ── the file ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheFileHasAHeaderAndOneLinePerRow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);
        await HireAsync(provider, "Cara", _salesId);

        ReportExportResult export = await ExportAsync(provider, "employees");
        string csv = await ReadCsvAsync(provider, export.Job!.Id);

        Assert.Equal(4, LinesOf(csv).Length);
        Assert.Contains("ada@acme.com", csv, StringComparison.Ordinal);
        Assert.Contains("ben@acme.com", csv, StringComparison.Ordinal);
    }

    // The header carries the catalogue's own labels, so the file reads the way the
    // screen did rather than exposing column keys.
    [SkippableFact]
    public async Task TheHeaderCarriesTheColumnLabelsInTheOrderAskedFor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportExportResult export = await ExportAsync(
            provider, "employees", columns: ["department", "fullName"]);

        string[] lines = LinesOf(await ReadCsvAsync(provider, export.Job!.Id));

        Assert.Equal("\"Department\",\"Name\"", lines[0]);
        Assert.Equal("\"Engineering\",\"Ada Adeyemi\"", lines[1]);
    }

    [SkippableFact]
    public async Task AFilterNarrowsTheFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        ReportExportResult export = await ExportAsync(
            provider,
            "employees",
            filters: new Dictionary<string, string?> { ["department"] = "Engineering" },
            columns: ["fullName"]);

        string csv = await ReadCsvAsync(provider, export.Job!.Id);

        Assert.Equal(2, LinesOf(csv).Length);
        Assert.Contains("Ada", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("Ben", csv, StringComparison.Ordinal);
    }

    // A quoting bug here shifts every later column by one, in a file somebody opens in
    // Excel and believes.
    [SkippableFact]
    public async Task AValueContainingACommaDoesNotShiftTheColumns()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Research, Design", Code = "RND" }))
            .Department!.Id;

        await HireAsync(provider, "Ada", departmentId);

        ReportExportResult export = await ExportAsync(
            provider, "employees", columns: ["department", "fullName"]);

        string[] lines = LinesOf(await ReadCsvAsync(provider, export.Job!.Id));

        Assert.Equal("\"Research, Design\",\"Ada Adeyemi\"", lines[1]);
    }

    // ── formats ─────────────────────────────────────────────────────────────

    // The extension and the content type follow what was actually written. A .csv
    // holding JSON opens as one long broken row, so this is worth pinning rather than
    // trusting.
    [SkippableFact]
    public async Task AJsonExportIsNamedAndWrittenAsJson()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        ReportExportResult export = await ExportAsync(
            provider,
            "employees",
            columns: ["fullName", "department"],
            format: ReportExportFormat.Json);

        ExportJobDto finished = (await Exports(provider).GetAsync(export.Job!.Id))!;

        Assert.EndsWith(".json", finished.FileName!, StringComparison.Ordinal);
        Assert.Equal(2, finished.RowCount);

        string body = await ReadCsvAsync(provider, export.Job!.Id);

        JsonElement[] rows = [.. JsonDocument.Parse(body).RootElement.EnumerateArray()];

        Assert.Equal(2, rows.Length);

        // Keyed by column key, not header: a JSON export is read by code, and a key is
        // stable where wording is not.
        Assert.Equal(
            ["fullName", "department"],
            rows[0].EnumerateObject().Select(property => property.Name).ToArray());

        Assert.Contains(
            "Ada Adeyemi",
            rows.Select(row => row.GetProperty("fullName").GetString()));
    }

    // Cells stay strings in JSON, as they are everywhere else in reporting. Guessing
    // types would make one column a number in one export and a string in the next,
    // depending on whether a row happened to be empty.
    [SkippableFact]
    public async Task JsonCellsAreStringsAndEmptyOnesAreNull()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportExportResult export = await ExportAsync(
            provider,
            "employees",
            columns: ["directReports", "salary"],
            format: ReportExportFormat.Json);

        JsonElement row = JsonDocument
            .Parse(await ReadCsvAsync(provider, export.Job!.Id))
            .RootElement[0];

        Assert.Equal(JsonValueKind.String, row.GetProperty("directReports").ValueKind);
        Assert.Equal("0", row.GetProperty("directReports").GetString());

        // No contract on file, so no pay — null rather than "0", which would read as
        // earning nothing.
        Assert.Equal(JsonValueKind.Null, row.GetProperty("salary").ValueKind);
    }

    [SkippableFact]
    public async Task CsvIsStillTheDefault()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportExportResult export = await ExportAsync(provider, "employees");
        ExportJobDto finished = (await Exports(provider).GetAsync(export.Job!.Id))!;

        Assert.EndsWith(".csv", finished.FileName!, StringComparison.Ordinal);
    }

    // ── the workbook ────────────────────────────────────────────────────────

    // Excel, which is what people meant when they asked for xlsx. CSV already opens in
    // it; what a real workbook adds is types, and the whole worth of this format is that
    // the numbers sum and the dates sort. ReportWorkbookTests pins the conversion; these
    // pin that the export path actually uses it.
    [SkippableFact]
    public async Task AnXlsxExportIsNamedAndServedAsAWorkbook()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        ReportExportResult export = await ExportAsync(
            provider,
            "employees",
            columns: ["fullName", "department"],
            format: ReportExportFormat.Xlsx);

        ExportJobDto finished = (await Exports(provider).GetAsync(export.Job!.Id))!;

        Assert.EndsWith(".xlsx", finished.FileName!, StringComparison.Ordinal);
        Assert.Equal(2, finished.RowCount);

        (_, string contentType) = await ReadFileAsync(provider, export.Job!.Id);

        // A workbook served as text/csv downloads as a file the browser mislabels and
        // Excel then refuses to open.
        Assert.Equal(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            contentType);
    }

    [SkippableFact]
    public async Task TheWorkbookHasAHeaderAndOneRowPerRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        ReportExportResult export = await ExportAsync(
            provider,
            "employees",
            columns: ["department", "fullName"],
            format: ReportExportFormat.Xlsx);

        IXLWorksheet sheet = await ReadSheetAsync(provider, export.Job!.Id);

        Assert.Equal("Department", sheet.Cell(1, 1).GetString());
        Assert.Equal("Name", sheet.Cell(1, 2).GetString());
        Assert.Equal(3, sheet.LastRowUsed()!.RowNumber());

        string[] names =
        [
            .. sheet.Column(2).CellsUsed()
                .Skip(1)
                .Select(cell => cell.GetString()),
        ];

        Assert.Contains("Ada Adeyemi", names);
        Assert.Contains("Ben Adeyemi", names);
    }

    // The reason to ship this format at all. A headcount column that lands as text sums
    // to zero, and the reports screen's charts are built on exactly these figures.
    [SkippableFact]
    public async Task NumbersAndDatesAreTypedInTheWorkbook()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportExportResult export = await ExportAsync(
            provider,
            "employees",
            columns: ["directReports", "startDate", "fullName"],
            format: ReportExportFormat.Xlsx);

        IXLWorksheet sheet = await ReadSheetAsync(provider, export.Job!.Id);

        Assert.Equal(XLDataType.Number, sheet.Cell(2, 1).DataType);
        Assert.Equal(0d, sheet.Cell(2, 1).GetDouble());

        Assert.Equal(XLDataType.DateTime, sheet.Cell(2, 2).DataType);
        Assert.Equal(new DateTime(2021, 1, 10), sheet.Cell(2, 2).GetDateTime());

        Assert.Equal(XLDataType.Text, sheet.Cell(2, 3).DataType);
    }

    // The sheet is named after the report, not Sheet1 — and the employees dataset is
    // labelled "Employees / Headcount", whose slash Excel forbids in a sheet name. An
    // unsanitised name does not make an odd tab; it throws, and the export fails for the
    // dataset people use most.
    [SkippableFact]
    public async Task TheSheetIsNamedAfterTheReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportExportResult export = await ExportAsync(
            provider, "employees", columns: ["fullName"], format: ReportExportFormat.Xlsx);

        Assert.Equal(
            "Employees - Headcount",
            (await ReadSheetAsync(provider, export.Job!.Id)).Name);
    }

    // An empty cell stays empty. No contract on file means no pay, and a zero there
    // would read as earning nothing — in a column somebody totals.
    [SkippableFact]
    public async Task AnAbsentFigureIsAnEmptyCellRatherThanZero()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        ReportExportResult export = await ExportAsync(
            provider, "employees", columns: ["salary"], format: ReportExportFormat.Xlsx);

        Assert.True((await ReadSheetAsync(provider, export.Job!.Id)).Cell(2, 1).IsEmpty());
    }

    // A format is a choice about the last step, not a second reader — so everything the
    // other formats are checked for still holds. The scope round trip is the one that
    // matters: a worker writing a workbook has no more right to the whole company than
    // one writing a CSV.
    [SkippableFact]
    public async Task AWorkbookHoldsOnlyTheRowsTheRequestersScopeReaches()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        await ActAsync(
            provider,
            adaId,
            "ada",
            new DataScope { Kind = DataScopeKind.Department, DepartmentIds = [_engineeringId] },
            "organization.employees");

        ReportExportResult export = await ExportAsync(
            provider, "employees", columns: ["fullName"], format: ReportExportFormat.Xlsx);

        IXLWorksheet sheet = await ReadSheetAsync(provider, export.Job!.Id);

        Assert.Equal(2, sheet.LastRowUsed()!.RowNumber());
        Assert.Equal("Ada Adeyemi", sheet.Cell(2, 1).GetString());
    }

    // ── the scope round trip ────────────────────────────────────────────────

    // The reason ReportExportFilters carries a scope at all. The worker has no request
    // behind it, so without this the file would hold every employee in the company.
    [SkippableFact]
    public async Task AnExportHoldsOnlyTheRowsTheRequestersScopeReaches()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await HireAsync(provider, "Ben", _salesId);

        await ActAsync(
            provider, adaId, "ada", DataScope.Departments(_engineeringId), "organization.employees");

        ReportExportResult export = await ExportAsync(provider, "employees", columns: ["fullName"]);

        Assert.True(export.Succeeded, export.Outcome.ToString());

        string csv = await ReadCsvAsync(provider, export.Job!.Id);

        Assert.Contains("Ada", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("Ben", csv, StringComparison.Ordinal);
    }

    // Asserted on the row itself as well as on the file, because this is the field that
    // would be silently absent if somebody simplified the filters record later. An
    // export with no stored scope is not an empty export; it is an unscoped one.
    [SkippableFact]
    public async Task TheResolvedScopeIsStoredOnTheJobForTheWorkerToReplay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ActAsync(
            provider, adaId, "ada", DataScope.Departments(_engineeringId), "organization.employees");

        ReportExportResult export = await ExportAsync(provider, "employees");

        ExportJob job;

        await using (MoteeDbContext read = fixture.CreateContext(_tenantId))
        {
            job = await read.ExportJobs.FindAsync(export.Job!.Id)
                ?? throw new InvalidOperationException("The export job was not written.");
        }

        ReportExportFilters stored = JsonSerializer.Deserialize<ReportExportFilters>(
            job.Filters, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.Equal("employees", stored.Dataset);
        Assert.Equal(DataScopeKind.Department, stored.Scope.Kind);
        Assert.Equal([_engineeringId], stored.Scope.DepartmentIds);

        // Travels too, because OwnDepartment and OwnBranch mean nothing without
        // knowing whose department.
        Assert.Equal(adaId, stored.ViewerEmployeeId);
    }

    // ── refusals ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnUnknownDatasetQueuesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ReportExportResult export = await ExportAsync(provider, "payroll-ledger");

        Assert.Equal(ReportOutcome.UnknownDataset, export.Outcome);
        Assert.Null(export.Job);
        Assert.Empty(await Exports(provider).MineAsync());
    }

    // Refused rather than ignored, and for the same reason a run is: a file that
    // quietly dropped the filter answers a different question and looks right doing it
    // — worse on a spreadsheet nobody can see the query behind.
    [SkippableFact]
    public async Task AFilterOnAnUnfilterableColumnIsRefusedAndNamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ReportExportResult export = await ExportAsync(
            provider,
            "employees",
            filters: new Dictionary<string, string?> { ["phone"] = "0801" });

        Assert.Equal(ReportOutcome.NotFilterable, export.Outcome);
        Assert.Equal("phone", export.Column);
        Assert.Empty(await Exports(provider).MineAsync());
    }

    // The self-service floor again. Every signed-in employee holds View at Self scope
    // on this module, so without the broader-than-Self rule anybody could export a
    // one-row report — and the export path must refuse exactly what the run path does.
    [SkippableFact]
    public async Task AnOrdinaryEmployeeCannotExportAnything()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        await ActAsync(provider, adaId, "ada", DataScope.Everything, "talent.performance");

        ReportExportResult export = await ExportAsync(provider, "employees");

        Assert.Equal(ReportOutcome.UnknownDataset, export.Outcome);
        Assert.Null(export.Job);
    }
}
