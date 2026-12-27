using Microsoft.EntityFrameworkCore;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Common;

// Who can act for an access level right now.
//
// Read live rather than snapshotted, so somebody who joined this morning can
// clear this morning's queue and somebody who left cannot hold one up. Shared
// by the approvals engine and the workflow engine, which ask the same question
// of the same tables — a second copy is a second answer the first time one of
// them is tightened.
internal static class AccessLevelHolders
{
    public static IQueryable<Guid> UserIds(MoteeDbContext dbContext, Guid accessLevelId) =>
        Counting(dbContext)
            .Where(assignment => assignment.AccessLevelId == accessLevelId)
            .Select(assignment => assignment.UserId);

    // The levels that have somebody behind them. The inverse is what matters: a step
    // routed to a level absent from this list is waiting on nobody, which is the gap the
    // owner stands in for — see ApproverResolution.StandsInForAsync.
    //
    // Expressed as a queryable rather than a list because its one caller needs it as a
    // correlated subquery over whatever steps the queue is already narrowing to.
    public static IQueryable<Guid> HeldLevelIds(MoteeDbContext dbContext) =>
        Counting(dbContext)
            .Select(assignment => assignment.AccessLevelId)
            .Distinct();

    // The assignments themselves, for a caller that has to narrow them further inside a
    // query of its own — the approvals queue asks "is anybody but the person this request
    // is about holding this level", which needs the rows rather than a count.
    public static IQueryable<UserAccessLevel> Eligible(MoteeDbContext dbContext) =>
        Counting(dbContext);

    // An assignment that counts for anything: an active level, held by somebody who has
    // not left. Written once because both readers above have to agree — a level counted
    // as held by one and empty by the other would hand the same step to two different
    // people, or to nobody.
    private static IQueryable<UserAccessLevel> Counting(MoteeDbContext dbContext) =>
        dbContext.UserAccessLevels
            .AsNoTracking()
            .Join(
                dbContext.AccessLevels.Where(level => level.Status == AccessLevelStatus.Active),
                assignment => assignment.AccessLevelId,
                level => level.Id,
                (assignment, _) => assignment)

            // A holder whose own employee record has gone inactive is a leaver
            // whose access has not been tidied up. Their queue is not somewhere
            // work should sit.
            //
            // Through the membership, because which employee an account is depends on the
            // company — and a level belongs to one company, so the assignment names it.
            .Where(assignment => !dbContext.TenantMemberships
                .Any(membership => membership.UserId == assignment.UserId
                    && membership.TenantId == assignment.TenantId
                    && membership.EmployeeId != null
                    && dbContext.Employees.Any(employee => employee.Id == membership.EmployeeId
                        && (employee.Status == EmployeeStatus.Inactive
                            || employee.Status == EmployeeStatus.Deleted))));

    // The employees behind those accounts, narrowed to a department where the
    // caller is scoped to one: a department-scoped workflow should not page the
    // whole company.
    public static async Task<IReadOnlyList<Guid>> EmployeeIdsAsync(
        MoteeDbContext dbContext,
        Guid accessLevelId,
        Guid? departmentId,
        CancellationToken cancellationToken)
    {
        IQueryable<Guid> userIds = UserIds(dbContext, accessLevelId);

        IQueryable<Guid> employeeIds = dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => userIds.Contains(membership.UserId)
                && membership.EmployeeId != null)
            .Select(membership => membership.EmployeeId!.Value);

        IQueryable<Employee> employees = dbContext.Employees
            .AsNoTracking()
            .Where(employee =>
                employeeIds.Contains(employee.Id)
                && EmployeeLifecycle.InPost.Contains(employee.Status));

        if (departmentId is Guid department)
        {
            employees = employees.Where(employee => employee.DepartmentId == department);
        }

        return await employees
            .Select(employee => employee.Id)
            .ToListAsync(cancellationToken);
    }
}
