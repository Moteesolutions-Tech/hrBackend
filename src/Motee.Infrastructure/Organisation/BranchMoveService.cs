using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Application.Organisation;
using Motee.Application.Tenancy;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

// Branch postings, and the chain that changes them.
//
// There is no approve or reject here, deliberately, which is the same shape as salary
// changes: a person's branch moves along exactly one path, so the answer to "who signed
// this off" is always the chain's history rather than "somebody called the endpoint".
//
// The one place this differs from pay is that the decision does not do the work. An
// approved move sits until its effective date arrives in the company's own day, and the
// sweep writes it onto the employee record then.
internal sealed class BranchMoveService(
    MoteeDbContext dbContext,
    IApprovalService approvals,
    ICurrentEmployee currentEmployee,
    IRequestContext requestContext,
    Authorization.EmployeeReach reach,
    Common.TenantDay tenantDay,
    TimeProvider timeProvider) : IBranchMoveService
{
    public async Task<IReadOnlyList<BranchMoveDto>?> ForAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (!await ReachesAsync(employeeId, viewer, cancellationToken))
        {
            return null;
        }

        BranchMove[] moves = await MovesAsync(employeeId, cancellationToken);

        // Their own record carries approved moves only. A refused transfer is a decision
        // about somebody taken without them, and a screen that shows it tells them their
        // manager asked for them to be moved and was turned down.
        IReadOnlyList<BranchMove> visible =
            await currentEmployee.IdAsync(cancellationToken) == employeeId
                ? BranchMoves.History(moves)
                : BranchMoves.Ordered(moves);

        return await DescribeAsync(visible, cancellationToken);
    }

    public async Task<BranchMoveResult> RequestAsync(
        Guid employeeId,
        BranchMoveRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.ReasonRequired);
        }

        if (!await ReachesAsync(employeeId, viewer, cancellationToken))
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.NoEmployeeRecord);
        }

        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.NoEmployeeRecord);
        }

        // Their first posting is set on their profile, not moved to. There is nothing to
        // move them from and nobody who would be deciding anything.
        if (employee.BranchId is not Guid fromBranchId)
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.NoCurrentBranch);
        }

        if (fromBranchId == request.ToBranchId)
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.SameBranch);
        }

        if (!await dbContext.Branches
            .AsNoTracking()
            .AnyAsync(branch => branch.Id == request.ToBranchId, cancellationToken))
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.BranchNotFound);
        }

        if (request.NewManagerId is Guid managerId)
        {
            if (managerId == employeeId)
            {
                return BranchMoveResult.Failed(BranchMoveOutcome.ManagerIsSelf);
            }

            if (!await dbContext.Employees
                .AsNoTracking()
                .AnyAsync(candidate => candidate.Id == managerId, cancellationToken))
            {
                return BranchMoveResult.Failed(BranchMoveOutcome.ManagerNotFound);
            }
        }

        BranchMove[] existing = await MovesAsync(employeeId, cancellationToken);

        if (BranchMoves.Pending(existing) is not null)
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.AlreadyPending);
        }

        // A move cannot start before the posting it replaces. Allowing it would leave the
        // history disagreeing with itself: two approved moves, and the older one the one
        // in force.
        if (BranchMoves.History(existing).LastOrDefault() is BranchMove current
            && request.EffectiveDate < current.EffectiveDate)
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.EffectiveBeforeCurrent);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        BranchMove move = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            Kind = BranchMoveKind.Transfer,
            FromBranchId = fromBranchId,
            ToBranchId = request.ToBranchId,
            FromJobTitle = employee.JobTitle,

            // Null when the title stays, rather than the current one echoed back: the
            // approver is reading what changes, and a title repeated in both columns
            // makes every move look like a promotion.
            ToJobTitle = Trimmed(request.NewJobTitle) is string title
                && !string.Equals(title, employee.JobTitle, StringComparison.Ordinal)
                    ? title
                    : null,
            FromManagerId = employee.ManagerId,
            ToManagerId = request.NewManagerId == employee.ManagerId
                ? null
                : request.NewManagerId,
            EffectiveDate = request.EffectiveDate,
            Reason = Trimmed(request.Reason),
            Status = BranchMoveStatus.PendingApproval,
            RequestedByUserId = CurrentUser(),
            RequestedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.BranchMoves.Add(move);
        await dbContext.SaveChangesAsync(cancellationToken);

        ApprovalResult review = await approvals.StartAsync(
            new StartApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.BranchMove,
                SubjectType = BranchMoves.SubjectType,
                SubjectId = move.Id,
                SubjectEmployeeId = employeeId,
                Title = "Branch move",
                Summary = await SummaryOfAsync(move, cancellationToken),
            },
            cancellationToken);

        // Refused rather than left standing, the salary reading rather than the exit one.
        // Nothing has happened yet that the company has to record: the person is still at
        // their desk, and a move stuck pending with no approver both lies on the record
        // and blocks the next request.
        if (!review.Succeeded)
        {
            dbContext.BranchMoves.Remove(move);
            await dbContext.SaveChangesAsync(cancellationToken);

            return BranchMoveResult.Failed(BranchMoveOutcome.NoApprovalChain);
        }

        move.ApprovalInstanceId = review.Approval!.Id;
        move.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return BranchMoveResult.Ok((await DescribeAsync([move], cancellationToken))[0]);
    }

    public async Task<BranchMoveResult> WithdrawAsync(
        Guid employeeId,
        Guid moveId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (!await ReachesAsync(employeeId, viewer, cancellationToken))
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.NoEmployeeRecord);
        }

        BranchMove? move = await dbContext.BranchMoves
            .FirstOrDefaultAsync(
                candidate => candidate.Id == moveId && candidate.EmployeeId == employeeId,
                cancellationToken);

        if (move is null)
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.NotFound);
        }

        if (!BranchMoves.CanWithdraw(move.Status))
        {
            return BranchMoveResult.Failed(BranchMoveOutcome.NotPending);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        move.Status = BranchMoveStatus.Withdrawn;
        move.DecidedByUserId = CurrentUser();
        move.DecidedAt = now;
        move.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        // The chain goes too, or the approver keeps a request in their queue for a
        // decision nobody is waiting on. Cancelling settles the instance, which calls the
        // observer back — and the observer finds the row already withdrawn and leaves it.
        if (move.ApprovalInstanceId is Guid instanceId)
        {
            await approvals.CancelAsync(
                instanceId, "Withdrawn by the requester.", cancellationToken);
        }

        return BranchMoveResult.Ok((await DescribeAsync([move], cancellationToken))[0]);
    }

    public async Task RecordInitialAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        // No branch to record, or a posting history already exists. Both are ordinary on
        // an intake path — a company with no branches set up, or somebody being
        // re-imported — and neither is worth failing a hire over.
        if (employee?.BranchId is not Guid branchId)
        {
            return;
        }

        if (await dbContext.BranchMoves
            .AsNoTracking()
            .AnyAsync(move => move.EmployeeId == employeeId, cancellationToken))
        {
            return;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        dbContext.BranchMoves.Add(new BranchMove
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            Kind = BranchMoveKind.Initial,
            ToBranchId = branchId,
            ToJobTitle = employee.JobTitle,
            ToManagerId = employee.ManagerId,

            // Their start date, so the posting history begins when they did. Today for
            // somebody with no start date recorded, which is the best available answer
            // and keeps the row orderable.
            EffectiveDate = employee.StartDate
                ?? await tenantDay.TodayAsync(cancellationToken),

            // Approved on arrival, with no chain and no approver. The offer said where
            // they would work; there is nobody left to ask.
            Status = BranchMoveStatus.Approved,

            // Already true of the employee record, so there is nothing for the sweep to
            // do. Stamped rather than left null, or every initial posting would come back
            // as due for ever.
            AppliedAt = now,
            RequestedByUserId = CurrentUser(),
            RequestedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }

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

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<bool> ReachesAsync(
        Guid employeeId, Viewer viewer, CancellationToken cancellationToken) =>
        await reach.Of(viewer)
            .AsNoTracking()
            .AnyAsync(employee => employee.Id == employeeId, cancellationToken);

    private async Task<BranchMove[]> MovesAsync(
        Guid employeeId, CancellationToken cancellationToken) =>
        [.. await dbContext.BranchMoves
            .AsNoTracking()
            .Where(move => move.EmployeeId == employeeId)
            .ToListAsync(cancellationToken)];

    // Branch names and the people's names, resolved at read time. One query each for the
    // lot rather than a join per row: a posting history is short, and the same two or
    // three sites appear all through it.
    private async Task<IReadOnlyList<BranchMoveDto>> DescribeAsync(
        IReadOnlyList<BranchMove> moves,
        CancellationToken cancellationToken)
    {
        if (moves.Count == 0)
        {
            return [];
        }

        Guid[] branchIds = [.. moves
            .SelectMany(move => new[] { move.FromBranchId, (Guid?)move.ToBranchId })
            .OfType<Guid>()
            .Distinct()];

        Dictionary<Guid, string> branches = await dbContext.Branches
            .AsNoTracking()
            .Where(branch => branchIds.Contains(branch.Id))
            .Select(branch => new { branch.Id, branch.Name })
            .ToDictionaryAsync(row => row.Id, row => row.Name, cancellationToken);

        Guid[] userIds = [.. moves
            .SelectMany(move => new[] { move.RequestedByUserId, move.DecidedByUserId })
            .OfType<Guid>()
            .Distinct()];

        Dictionary<Guid, string> names = userIds.Length == 0
            ? []
            : (await dbContext.Users
                .AsNoTracking()
                .Where(user => userIds.Contains(user.Id))
                .Select(user => new { user.Id, user.FirstName, user.LastName })
                .ToListAsync(cancellationToken))
                .ToDictionary(row => row.Id, row => $"{row.FirstName} {row.LastName}".Trim());

        return
        [
            .. moves.Select(move => new BranchMoveDto
            {
                Id = move.Id,
                Kind = move.Kind,
                FromBranchId = move.FromBranchId,
                FromBranchName = move.FromBranchId is Guid from
                    ? branches.GetValueOrDefault(from)
                    : null,
                ToBranchId = move.ToBranchId,

                // A branch somebody deleted still has to read as something. Its name is
                // gone, and "—" on a posting history is worse than saying so.
                ToBranchName = branches.GetValueOrDefault(move.ToBranchId) ?? "Removed branch",
                FromJobTitle = move.FromJobTitle,
                ToJobTitle = move.ToJobTitle,
                FromManagerId = move.FromManagerId,
                ToManagerId = move.ToManagerId,
                EffectiveDate = move.EffectiveDate,
                Reason = move.Reason,
                Status = move.Status,
                RequestedByUserId = move.RequestedByUserId,
                RequestedByName = Named(move.RequestedByUserId, names),
                RequestedAt = move.RequestedAt,
                DecidedByName = Named(move.DecidedByUserId, names),
                DecidedAt = move.DecidedAt,
                ApprovalInstanceId = move.ApprovalInstanceId,
            }),
        ];
    }

    private static string? Named(Guid? userId, IReadOnlyDictionary<Guid, string> names) =>
        userId is Guid id && names.TryGetValue(id, out string? name) ? name : null;

    // Where to where and from when. Not whose record it is: the register already says
    // that, and the approver is deciding on the move.
    private async Task<string> SummaryOfAsync(
        BranchMove move, CancellationToken cancellationToken)
    {
        Dictionary<Guid, string> branches = await dbContext.Branches
            .AsNoTracking()
            .Where(branch => branch.Id == move.ToBranchId || branch.Id == move.FromBranchId)
            .Select(branch => new { branch.Id, branch.Name })
            .ToDictionaryAsync(row => row.Id, row => row.Name, cancellationToken);

        string to = branches.GetValueOrDefault(move.ToBranchId) ?? "another branch";
        string moving = move.FromBranchId is Guid from
            ? $"{branches.GetValueOrDefault(from) ?? "their branch"} → {to}"
            : to;

        string title = move.ToJobTitle is string job ? $" · as {job}" : string.Empty;

        return $"{moving} · from {move.EffectiveDate:yyyy-MM-dd}{title}";
    }
}
