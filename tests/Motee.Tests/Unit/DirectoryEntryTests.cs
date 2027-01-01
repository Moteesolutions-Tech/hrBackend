using System.Reflection;
using Motee.Application.Employees;

namespace Motee.Tests.Unit;

// An inventory, like SelfServiceReadGateTests.
//
// GET /employees/directory is open to every signed-in employee, with no scope narrowing
// at all. What makes that safe is not who asks but what comes back: pass-level facts
// only — a name, a face, a job title, a department, a site and who somebody reports to.
//
// So the danger is not a change to the route, it is a field quietly added to the DTO.
// Somebody adds Phone because a screen wanted it, or Status, or StartDate, and the whole
// company can read it with no permission at all and nothing fails. This fails.
//
// Adding a field here means deciding it is printed on a staff pass. If it is not, it
// belongs on EmployeeDto behind organization.employees.
public class DirectoryEntryTests
{
    private static readonly HashSet<string> Pass =
    [
        nameof(DirectoryEntryDto.Id),
        nameof(DirectoryEntryDto.Name),
        nameof(DirectoryEntryDto.Initials),
        nameof(DirectoryEntryDto.AvatarFileId),
        nameof(DirectoryEntryDto.AvatarUrl),
        nameof(DirectoryEntryDto.Email),
        nameof(DirectoryEntryDto.JobTitle),
        nameof(DirectoryEntryDto.DepartmentId),
        nameof(DirectoryEntryDto.Department),
        nameof(DirectoryEntryDto.BranchId),
        nameof(DirectoryEntryDto.BranchName),
        nameof(DirectoryEntryDto.ManagerId),
        nameof(DirectoryEntryDto.ManagerName),
    ];

    [Fact]
    public void TheDirectoryCarriesNothingBeyondAStaffPass()
    {
        string[] carried =
        [
            .. typeof(DirectoryEntryDto)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(property => property.Name)
                .Where(name => name != "EqualityContract"),
        ];

        string[] added = [.. carried.Where(name => !Pass.Contains(name)).Order()];

        Assert.True(
            added.Length == 0,
            "DirectoryEntryDto is read by every signed-in employee with no permission "
            + "check. These fields are new and are not on a staff pass: "
            + string.Join(", ", added)
            + ". Put them on EmployeeDto, behind organization.employees, or add them "
            + "here deliberately.");
    }
}
