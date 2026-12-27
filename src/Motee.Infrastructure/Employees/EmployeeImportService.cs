using FluentValidation;
using FluentValidation.Results;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Assets;
using Motee.Application.Employees;
using Motee.Domain.Employees;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Employees;

internal sealed class EmployeeImportService(
    MoteeDbContext dbContext,
    IEmployeeService employees,
    IEmployeeInvitationService invitations,
    IValidator<EmployeeImportRow> validator) : IEmployeeImportService
{
    public async Task<EmployeeImportResult> ImportAsync(
        IReadOnlyList<EmployeeImportRow> rows,
        bool sendInvitations = true,
        EmployeeImportKind kind = EmployeeImportKind.Existing,
        CancellationToken cancellationToken = default)
    {
        List<EmployeeImportError> errors = [];
        int imported = 0;
        int invited = 0;

        // Departments are read once rather than per row: a file of 200 people rarely
        // spans more than a handful, and 200 lookups for the same five names is waste.
        Dictionary<string, Guid> departments = await DepartmentsByNameAsync(cancellationToken);

        // Asked once, before the first row, and not again as the file goes in. A company
        // with nobody on the books is migrating its existing staff, and a roster has
        // people at the top of it who report to no one — so the whole file is let
        // through without managers. A company that already employs somebody is adding
        // to a chart that exists, and every row has to say where it hangs off it.
        //
        // Per row would mean row 1 creates somebody, and rows 2 onwards are refused for
        // a company that was empty when HR pressed upload. This is also the rule the
        // upload screen checks before sending — see checkBulkManagers in the frontend.
        bool managerRequired = await employees.NeedsManagerAsync(cancellationToken);

        // Row by row rather than one transaction. A file of 200 with three typos is
        // the normal case, and rejecting all of it means fixing one cell and
        // re-uploading everything.
        for (int index = 0; index < rows.Count; index++)
        {
            EmployeeImportRow row = rows[index];
            int rowNumber = index + 1;

            ValidationResult validation = await validator.ValidateAsync(row, cancellationToken);

            if (!validation.IsValid)
            {
                errors.Add(Error(rowNumber, row,
                    string.Join(" ", validation.Errors.Select(error => error.ErrorMessage))));

                continue;
            }

            if (!departments.TryGetValue(Key(row.Department), out Guid departmentId))
            {
                errors.Add(Error(rowNumber, row,
                    $"No department named \"{row.Department.Trim()}\". "
                    + "Create it before importing, or correct the spelling."));

                continue;
            }

            // Resolved per row, not up front: a manager may be someone imported a few
            // lines earlier in this same file.
            (Guid? managerId, string? managerProblem) =
                await ResolveManagerAsync(row.Manager, cancellationToken);

            if (managerProblem is not null)
            {
                errors.Add(Error(rowNumber, row, managerProblem));
                continue;
            }

            // A blank Manager column used to be let through. It is a row error once the
            // company has anybody in post — see IEmployeeService.NeedsManagerAsync.
            if (managerId is null && managerRequired)
            {
                errors.Add(Error(
                    rowNumber, row, MessageFor(EmployeeOutcome.ManagerRequired)));

                continue;
            }

            // A salary needs a day it began on, and neither column has one.
            //
            // Refused by name rather than dated from today. A file of existing staff is
            // the main thing imported, and for them a salary that the record claims
            // started the morning the file was uploaded is simply false — it would read
            // as fact to everyone who saw it afterwards, with nothing to mark it as a
            // guess. One row named here costs a correction; a silent default costs
            // trust in the whole history.
            if (row.StartingSalary is not null
                && row.SalaryEffectiveDate is null
                && row.StartDate is null)
            {
                errors.Add(Error(rowNumber, row, UndatedSalary));

                continue;
            }

            EmployeeResult result = await employees.CreateAsync(
                ToRequest(row, departmentId, managerId, kind),
                OnboardingMethod.Bulk,
                cancellationToken);

            if (result.Succeeded)
            {
                imported++;

                // A password link, not an onboarding one — the record is complete, so
                // there is nothing for them to fill in and nothing to show them. A
                // send that does not happen is not a failed import: the person is on
                // the books, and HR can send it again from the row actions.
                if (sendInvitations
                    && (await invitations.IssueAsync(result.Employee!.Id, cancellationToken))
                        .Succeeded)
                {
                    invited++;
                }

                continue;
            }

            errors.Add(Error(rowNumber, row, MessageFor(result.Outcome)));
        }

        return new EmployeeImportResult
        {
            Imported = imported,
            Failed = errors.Count,
            Invited = invited,
            Errors = errors,
        };
    }

    private async Task<Dictionary<string, Guid>> DepartmentsByNameAsync(
        CancellationToken cancellationToken)
    {
        List<(string Name, Guid Id)> all = await dbContext.Departments
            .AsNoTracking()
            .Select(department => new ValueTuple<string, Guid>(department.Name, department.Id))
            .ToListAsync(cancellationToken);

        Dictionary<string, Guid> byName = [];

        foreach ((string name, Guid id) in all)
        {
            // Two departments cannot share a name within a tenant, so the first wins
            // and there is nothing to disambiguate.
            byName.TryAdd(Key(name), id);
        }

        return byName;
    }

    // Email is unambiguous. A name is not — two people called Chidi Okonkwo is a
    // normal thing in a company of any size, and silently picking one of them would
    // put someone under the wrong manager.
    private async Task<(Guid? ManagerId, string? Problem)> ResolveManagerAsync(
        string? manager,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(manager))
        {
            return (null, null);
        }

        string wanted = manager.Trim();

        if (wanted.Contains('@', StringComparison.Ordinal))
        {
            Guid found = await dbContext.Employees
                .Where(employee => employee.Email.ToUpper() == wanted.ToUpper(null))
                .Select(employee => employee.Id)
                .FirstOrDefaultAsync(cancellationToken);

            return found == Guid.Empty
                ? (null, $"No employee with the email \"{wanted}\" to report to.")
                : (found, null);
        }

        List<Guid> matches = await dbContext.Employees
            .Where(employee =>
                (employee.FirstName + " " + employee.LastName).ToUpper() == wanted.ToUpper(null))
            .Select(employee => employee.Id)
            .Take(2)
            .ToListAsync(cancellationToken);

        return matches.Count switch
        {
            0 => (null, $"No employee named \"{wanted}\" to report to. "
                + "Managers must appear above their reports in the file."),

            1 => (matches[0], null),

            _ => (null, $"More than one employee is named \"{wanted}\". "
                + "Use their email address instead."),
        };
    }

    private static EmployeeRequest ToRequest(
        EmployeeImportRow row,
        Guid departmentId,
        Guid? managerId,
        EmployeeImportKind kind) => new()
    {
        EmployeeNumber = row.EmployeeNumber,
        FirstName = row.FirstName,
        MiddleName = row.MiddleName,
        LastName = row.LastName,
        Email = row.Email,
        Phone = row.Phone ?? string.Empty,
        JobTitle = row.JobTitle,
        DepartmentId = departmentId,
        ManagerId = managerId,
        EmploymentType = row.EmploymentType!.Value,
        StartDate = row.StartDate,
        WorkLocation = row.WorkLocation,
        WorkMode = row.WorkMode,
        Grade = row.Grade,

        // An import is a record of people who already work here, so they are Active
        // unless the file says otherwise. Pending would put the whole company into an
        // onboarding pipeline they finished years ago.
        //
        // Unless the upload says it is a file of new hires, which is the other real
        // case: a company that recruits in intakes has twenty people starting in March
        // and wants each of them onboarded. The row still wins where it states a
        // status — the switch only decides what silence means.
        Status = row.Status
            ?? (kind == EmployeeImportKind.NewHire
                ? EmployeeStatus.Pending
                : EmployeeStatus.Active),
        Assets = AssetsFor(row),

        // Straight through to CreateAsync, which writes the first entry in their pay
        // history. A file with a salary column and no period reads as a year's pay, the
        // same default the manual form and the invitation arrive at.
        StartingSalary = row.StartingSalary,
        Currency = row.Currency,
        SalaryPeriod = row.SalaryPeriod ?? Domain.Compensation.SalaryPeriod.Yearly,
        SalaryEffectiveDate = row.SalaryEffectiveDate,
    };

    private static IReadOnlyList<AssetRequest>? AssetsFor(EmployeeImportRow row) =>
        string.IsNullOrWhiteSpace(row.AssetTag)
            ? null
            : [
                new AssetRequest
                {
                    Tag = row.AssetTag,
                    Name = row.AssetName!,
                    Category = row.AssetCategory,
                    SerialNumber = row.AssetSerialNumber,
                    AssignedDate = row.AssetAssignedDate ?? row.StartDate,
                },
            ];

    // Names both columns, because either one fixes it and the person reading this is
    // looking at a spreadsheet rather than at the API.
    private const string UndatedSalary =
        "This row has a salary but no date for it. Fill in either the start date or "
        + "the salary effective date.";

    private static EmployeeImportError Error(int row, EmployeeImportRow source, string message) =>
        new() { Row = row, Email = source.Email, Message = message };

    private static string Key(string value) => value.Trim().ToUpperInvariant();

    private static string MessageFor(EmployeeOutcome outcome) => outcome switch
    {
        EmployeeOutcome.DuplicateEmail => "An employee with that email already exists.",
        EmployeeOutcome.DuplicateEmployeeNumber => "That employee ID is already in use.",
        EmployeeOutcome.UnknownDepartment => "That department does not exist.",
        EmployeeOutcome.UnknownManager => "That manager does not exist.",
        EmployeeOutcome.ManagerRequired => "Line manager is required.",
        EmployeeOutcome.ManagerCycle => "That manager would create a reporting loop.",
        EmployeeOutcome.DuplicateAssetTag => "That asset tag is already in use.",
        _ => "Could not import this row.",
    };
}
