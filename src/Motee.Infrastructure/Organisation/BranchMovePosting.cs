using Microsoft.EntityFrameworkCore;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

// The one piece of code that moves an employee between branches.
//
// It used to live on BranchMoveService, which made the hourly sweep the only caller
// and so the only way a move ever landed. That was right for a transfer agreed weeks
// in advance and wrong for the common case: a move approved today, effective today,
// sat there until the sweep ran at half past, so HR approved a transfer and watched
// the employee stay where they were for up to an hour.
//
// Lifted out rather than copied into the observer, because the rule that there is
// exactly one writer is what keeps the sweep and the approval from disagreeing.
internal sealed class BranchMovePosting(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    public async Task<int> ApplyDueAsync(
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        List<BranchMove> due = await dbContext.BranchMoves
            .Where(move => move.Status == BranchMoveStatus.Approved
                && move.AppliedAt == null
                && move.EffectiveDate <= today)
            .OrderBy(move => move.EffectiveDate)
            .ThenBy(move => move.CreatedAt)
            .ToListAsync(cancellationToken);

        if (due.Count == 0)
        {
            return 0;
        }

        Guid[] employeeIds = [.. due.Select(move => move.EmployeeId).Distinct()];

        Dictionary<Guid, Employee> employees = await dbContext.Employees
            .Where(employee => employeeIds.Contains(employee.Id))
            .ToDictionaryAsync(employee => employee.Id, cancellationToken);

        DateTimeOffset now = timeProvider.GetUtcNow();
        int applied = 0;

        // In date order, so two moves whose dates both passed while nothing ran leave the
        // employee where the later one puts them rather than where the loop happened to
        // finish.
        foreach (BranchMove move in due)
        {
            move.AppliedAt = now;
            move.UpdatedAt = now;

            // A move for somebody since deleted still gets stamped. Leaving it unapplied
            // would have the sweep pick it up again every hour for ever.
            if (!employees.TryGetValue(move.EmployeeId, out Employee? employee))
            {
                continue;
            }

            employee.BranchId = move.ToBranchId;

            if (move.ToJobTitle is string title)
            {
                employee.JobTitle = title;
            }

            if (move.ToManagerId is Guid manager)
            {
                employee.ManagerId = manager;
            }

            employee.UpdatedAt = now;
            applied++;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return applied;
    }
}
