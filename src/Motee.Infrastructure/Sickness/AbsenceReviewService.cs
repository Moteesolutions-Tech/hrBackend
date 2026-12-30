using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Sickness;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// HR managing somebody's attendance, and the record of them doing it.
//
// The safeguard is the part worth reading. A Bradford score counts disability-related
// absence like any other, so nothing here may turn one into a sanction unprompted: a
// formal attendance meeting is refused until HR has confirmed they considered
// disability, pregnancy, adjustments and the person's other circumstances. The other
// outcomes are support, a referral, an adjustment or leaving somebody alone, and those
// are not held behind anything.
internal sealed class AbsenceReviewService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    Authorization.EmployeeReach reach,
    TimeProvider timeProvider) : IAbsenceReviewService
{
    // Whose cases this caller may see, which no filter on the query can widen. The same
    // register the sickness board narrows through, so a manager who may see that their
    // team is off cannot read the whole company's attendance cases by not sending a
    // filter.
    private IQueryable<AbsenceReviewCase> Narrow(
        IQueryable<AbsenceReviewCase> rows, Viewer viewer)
    {
        // Null means everybody, which is not the same as nobody: a viewer who reaches
        // nobody gets an empty set here and must see nothing.
        if (viewer.ReachesEveryone)
        {
            return rows;
        }

        IQueryable<Guid> reachable = reach.IdsOf(viewer);

        return rows.Where(row => reachable.Contains(row.EmployeeId));
    }

    public async Task<IReadOnlyList<AbsenceReviewDto>> ListAsync(
        AbsenceReviewQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        IQueryable<AbsenceReviewCase> cases = Narrow(
            dbContext.AbsenceReviewCases.AsNoTracking(), viewer);

        if (query.Status is ReviewCaseStatus status)
        {
            cases = cases.Where(row => row.Status == status);
        }

        if (query.EmployeeId is Guid employeeId)
        {
            cases = cases.Where(row => row.EmployeeId == employeeId);
        }

        return await DescribeAsync(
            await cases.OrderByDescending(row => row.OpenedAt).ToListAsync(cancellationToken),
            cancellationToken);
    }

    public async Task<AbsenceReviewResult> OpenAsync(
        AbsenceReviewRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // Asked of the narrowed register rather than of ReachesAsync, which short-circuits
        // for a whole-company viewer and so would answer yes for an id that is not an
        // employee at all. This has to answer both halves — exists, and within reach —
        // and one query over the narrowed set does.
        //
        // Somebody out of reach reads as not working here, the same as the sickness
        // register's read by id. Opening a case against an id is how you would find out
        // who a company employs otherwise.
        if (!await reach.Of(viewer)
            .AnyAsync(employee => employee.Id == request.EmployeeId, cancellationToken))
        {
            return AbsenceReviewResult.Failed(AbsenceReviewOutcome.EmployeeNotFound);
        }

        // Reported as B20. Reach includes the holder, so without this a manager could
        // open a review into their own absence and close it with their own outcome.
        if (TheirOwn(viewer, request.EmployeeId))
        {
            return AbsenceReviewResult.Refused(AbsenceReviewRefusal.TheirOwnCase);
        }

        // Checked without the viewer's narrowing. An open case belonging to somebody the
        // caller cannot see is still an open case, and reporting "no case here" would let
        // two of them exist.
        //
        // One live case per person. Two is two officers writing up one conversation,
        // and nothing downstream could choose between their outcomes.
        if (await dbContext.AbsenceReviewCases.AnyAsync(
            row => row.EmployeeId == request.EmployeeId
                && row.Status != ReviewCaseStatus.Closed,
            cancellationToken))
        {
            return AbsenceReviewResult.Refused(AbsenceReviewRefusal.AlreadyUnderReview);
        }

        if (!await TheirsAsync(request.RecordIds, request.EmployeeId, cancellationToken))
        {
            return AbsenceReviewResult.Refused(AbsenceReviewRefusal.RecordIsNotTheirs);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        AbsenceReviewCase opened = new()
        {
            Id = Guid.NewGuid(),
            TenantId = currentTenant.TenantId ?? Guid.Empty,
            EmployeeId = request.EmployeeId,
            Trigger = request.Trigger,
            Action = request.Action,
            ScoreAtOpen = request.ScoreAtOpen,
            Status = ReviewCaseStatus.Open,
            RecordIds = [.. request.RecordIds],
            DueDate = request.DueDate,
            OwnerUserId = UserId(),
            OpenedAt = now,
            UpdatedAt = now,
        };

        dbContext.AbsenceReviewCases.Add(opened);

        await dbContext.SaveChangesAsync(cancellationToken);

        return AbsenceReviewResult.Ok(await DescribeOneAsync(opened, cancellationToken));
    }

    public async Task<AbsenceReviewResult> UpdateAsync(
        Guid id,
        AbsenceReviewUpdate update,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        AbsenceReviewCase? row = await Narrow(dbContext.AbsenceReviewCases, viewer)
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (row is null)
        {
            return AbsenceReviewResult.Failed(AbsenceReviewOutcome.NotFound);
        }

        // A closed case is the record of a decision. Reopening it to write a different
        // outcome over the one somebody acted on is not an edit, it is a rewrite.
        if (row.Status == ReviewCaseStatus.Closed)
        {
            return AbsenceReviewResult.Refused(AbsenceReviewRefusal.AlreadyClosed);
        }

        // The other half of B20. Opening is refused above; without this, a case opened
        // by somebody else could still be closed by its own subject, with their own
        // outcome on it.
        if (TheirOwn(viewer, row.EmployeeId))
        {
            return AbsenceReviewResult.Refused(AbsenceReviewRefusal.TheirOwnCase);
        }

        if (update.RecordIds is IReadOnlyList<Guid> records
            && !await TheirsAsync(records, row.EmployeeId, cancellationToken))
        {
            return AbsenceReviewResult.Refused(AbsenceReviewRefusal.RecordIsNotTheirs);
        }

        ReviewCaseStatus status = update.Status ?? row.Status;
        ReviewOutcome? outcome = update.Outcome ?? row.Outcome;
        ReviewConsiderations considerations = update.Considerations ?? row.Considerations;

        if (status == ReviewCaseStatus.Closed && outcome is null)
        {
            return AbsenceReviewResult.Refused(AbsenceReviewRefusal.OutcomeRequiredToClose);
        }

        // The safeguard, checked against the considerations as they will stand after this
        // save rather than as they stood before it — the screen ticks the boxes and
        // records the outcome in one action, and reading the old values would refuse a
        // request that carries its own justification.
        if (outcome is ReviewOutcome decided
            && AbsenceReviews.NeedsEverythingConsidered(decided)
            && !considerations.Complete)
        {
            return AbsenceReviewResult.Refused(AbsenceReviewRefusal.ConsiderationsIncomplete);
        }

        row.Status = status;
        row.Outcome = outcome;
        row.Considerations = considerations;
        row.OutcomeNotes = update.OutcomeNotes ?? row.OutcomeNotes;
        row.DueDate = update.DueDate ?? row.DueDate;

        if (update.RecordIds is IReadOnlyList<Guid> wanted)
        {
            row.RecordIds = [.. wanted];
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        if (status == ReviewCaseStatus.Closed)
        {
            row.ClosedByUserId = UserId();
            row.ClosedAt = now;
        }

        row.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return AbsenceReviewResult.Ok(await DescribeOneAsync(row, cancellationToken));
    }

    // Whether this caller is acting on their own case without the reach that would make
    // it their job.
    //
    // Company-wide rather than "not a manager", for the same reason the employee writes
    // use that line: HR acts on everybody and themselves with them, and refusing that
    // would leave a one-officer company unable to record a case at all.
    private static bool TheirOwn(Viewer viewer, Guid employeeId) =>
        viewer.EmployeeId == employeeId && viewer.Scope.Kind < DataScopeKind.All;

    // Whether every absence named belongs to this person. A case about one employee
    // carrying another's absence would put their dates on the wrong file.
    private async Task<bool> TheirsAsync(
        IReadOnlyList<Guid> recordIds,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        if (recordIds.Count == 0)
        {
            return true;
        }

        List<Guid> wanted = [.. recordIds.Distinct()];

        return await dbContext.SicknessRecords
            .AsNoTracking()
            .CountAsync(
                record => wanted.Contains(record.Id) && record.EmployeeId == employeeId,
                cancellationToken) == wanted.Count;
    }

    private async Task<AbsenceReviewDto> DescribeOneAsync(
        AbsenceReviewCase row, CancellationToken cancellationToken) =>
        (await DescribeAsync([row], cancellationToken))[0];

    private async Task<IReadOnlyList<AbsenceReviewDto>> DescribeAsync(
        List<AbsenceReviewCase> cases,
        CancellationToken cancellationToken)
    {
        if (cases.Count == 0)
        {
            return [];
        }

        List<Guid> employeeIds = [.. cases.Select(row => row.EmployeeId).Distinct()];

        Dictionary<Guid, string> people = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .ToDictionaryAsync(
                employee => employee.Id,
                employee => (employee.FirstName + " " + employee.LastName).Trim(),
                cancellationToken);

        Dictionary<Guid, string> users = await UsersAsync(cases, cancellationToken);

        return
        [
            .. cases.Select(row => new AbsenceReviewDto
            {
                Id = row.Id,
                EmployeeId = row.EmployeeId,
                EmployeeName = people.GetValueOrDefault(row.EmployeeId, string.Empty),
                Trigger = row.Trigger,
                Action = row.Action,
                ScoreAtOpen = row.ScoreAtOpen,
                Status = row.Status,
                RecordIds = row.RecordIds,
                Considerations = row.Considerations,
                Outcome = row.Outcome,
                OutcomeNotes = row.OutcomeNotes,
                DueDate = row.DueDate,
                Owner = row.OwnerUserId is Guid owner
                    ? users.GetValueOrDefault(owner)
                    : null,
                OpenedAt = row.OpenedAt,
                ClosedBy = row.ClosedByUserId is Guid closer
                    ? users.GetValueOrDefault(closer)
                    : null,
                ClosedAt = row.ClosedAt,
            }),
        ];
    }

    // Users are not tenant-scoped — login has to find an account before there is a
    // tenant to scope to — so this needs its own tenant clause.
    private async Task<Dictionary<Guid, string>> UsersAsync(
        List<AbsenceReviewCase> cases,
        CancellationToken cancellationToken)
    {
        List<Guid> ids =
        [
            .. cases
                .SelectMany(row => new[] { row.OwnerUserId, row.ClosedByUserId })
                .OfType<Guid>()
                .Distinct(),
        ];

        if (ids.Count == 0)
        {
            return [];
        }

        Guid tenantId = cases[0].TenantId;

        IQueryable<Guid> here = dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == tenantId)
            .Select(membership => membership.UserId);

        return await dbContext.Users
            .AsNoTracking()
            .Where(user => here.Contains(user.Id) && ids.Contains(user.Id))
            .ToDictionaryAsync(
                user => user.Id,
                user => (user.FirstName + " " + user.LastName).Trim(),
                cancellationToken);
    }

    private Guid? UserId() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;
}
