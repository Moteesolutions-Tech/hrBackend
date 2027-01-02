using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Application.Compensation;
using Motee.Application.Countries;
using Motee.Application.Tenancy;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Compensation;
using Motee.Domain.Employees;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Compensation;

internal sealed class CompensationService(
    MoteeDbContext dbContext,
    IApprovalService approvals,
    ICountryProfileProvider countries,
    ICurrentEmployee currentEmployee,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    Authorization.EmployeeReach reach,
    Common.TenantDay tenantDay,
    TimeProvider timeProvider) : ICompensationService
{
    public async Task<CompensationDto?> ForAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (!await ReachesAsync(employeeId, viewer, cancellationToken))
        {
            return null;
        }

        DateOnly today = await tenantDay.TodayAsync(cancellationToken);
        SalaryChange[] changes = await ChangesAsync(employeeId, cancellationToken);
        CompensationView view = Domain.Compensation.Compensation.ViewOf(changes, today);
        IReadOnlyDictionary<Guid, string> names = await NamesAsync(changes, cancellationToken);

        return new CompensationDto
        {
            Current = Describe(view.Current, names),
            Upcoming = Describe(view.Upcoming, names),
            Pending = Describe(view.Pending, names),
        };
    }

    public async Task<IReadOnlyList<SalaryChangeDto>?> HistoryAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (!await ReachesAsync(employeeId, viewer, cancellationToken))
        {
            return null;
        }

        SalaryChange[] changes = await ChangesAsync(employeeId, cancellationToken);
        IReadOnlyDictionary<Guid, string> names = await NamesAsync(changes, cancellationToken);

        // Every entry, refused and withdrawn ones included. This is the HR view of a
        // record, where "we asked and Finance said no" is part of what happened —
        // unlike the employee's own history, which carries approved changes only.
        return [.. changes
            .OrderByDescending(change => change.EffectiveDate)
            .ThenByDescending(change => change.CreatedAt)
            .Select(change => Describe(change, names)!)];
    }

    public async Task<MyCompensationDto?> MineAsync(CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid employeeId)
        {
            return null;
        }

        DateOnly today = await tenantDay.TodayAsync(cancellationToken);
        SalaryChange[] changes = await ChangesAsync(employeeId, cancellationToken);
        IReadOnlyDictionary<Guid, string> names = await NamesAsync(changes, cancellationToken);

        return new MyCompensationDto
        {
            Current = Describe(
                Domain.Compensation.Compensation.ViewOf(changes, today).Current, names),

            // Approved only. Somebody should not learn from their own pay screen that
            // their manager asked for a raise on their behalf and was turned down.
            History = [.. Domain.Compensation.Compensation.History(changes)
                .Select(change => Describe(change, names)!)],
        };
    }

    public async Task<PagedResult<CompensationRecordDto>> ListAsync(
        PagedQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        IQueryable<Employee> reachable = reach.Of(viewer).AsNoTracking();

        int total = await reachable.CountAsync(cancellationToken);

        if (total == 0)
        {
            return PagedResult<CompensationRecordDto>.Empty(query.Page, query.PageSize);
        }

        // The people first, then their changes in one further query. Projecting the
        // changes inside the page would make this one join per employee and return the
        // same employee row once per change.
        var people = await reachable
            .OrderBy(employee => employee.FirstName)
            .ThenBy(employee => employee.LastName)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .Select(employee => new
            {
                employee.Id,
                employee.FirstName,
                employee.LastName,
                employee.EmployeeNumber,
                employee.JobTitle,
                // Sub-selects rather than navigations: Employee has none, by design —
                // the department and the branch are ids on the row.
                DepartmentName = dbContext.Departments
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name)
                    .FirstOrDefault(),
                BranchName = dbContext.Branches
                    .Where(branch => branch.Id == employee.BranchId)
                    .Select(branch => branch.Name)
                    .FirstOrDefault(),
                employee.EmploymentType,
            })
            .ToListAsync(cancellationToken);

        Guid[] ids = [.. people.Select(person => person.Id)];

        List<SalaryChange> changes = await dbContext.SalaryChanges
            .AsNoTracking()
            .Where(change => ids.Contains(change.EmployeeId))
            .ToListAsync(cancellationToken);

        IReadOnlyDictionary<Guid, string> names = await NamesAsync(changes, cancellationToken);

        return new PagedResult<CompensationRecordDto>
        {
            Items =
            [
                .. people.Select(person => new CompensationRecordDto
                {
                    EmployeeId = person.Id,
                    EmployeeName = $"{person.FirstName} {person.LastName}".Trim(),
                    EmployeeNumber = person.EmployeeNumber,
                    JobTitle = person.JobTitle,
                    DepartmentName = person.DepartmentName,
                    BranchName = person.BranchName,
                    EmploymentType = person.EmploymentType.ToString(),
                    Changes =
                    [
                        .. changes
                            .Where(change => change.EmployeeId == person.Id)
                            .OrderByDescending(change => change.EffectiveDate)
                            .ThenByDescending(change => change.CreatedAt)
                            .Select(change => Describe(change, names)!),
                    ],
                }),
            ],
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<SalaryChangeResult> RequestAsync(
        Guid employeeId,
        SalaryChangeRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (request.NewAmount <= 0m)
        {
            return SalaryChangeResult.Failed(CompensationOutcome.AmountNotPositive);
        }

        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return SalaryChangeResult.Failed(CompensationOutcome.CurrencyMissing);
        }

        if (!await ReachesAsync(employeeId, viewer, cancellationToken))
        {
            return SalaryChangeResult.Failed(CompensationOutcome.NoEmployeeRecord);
        }

        SalaryChange[] existing = await ChangesAsync(employeeId, cancellationToken);

        // A starting salary is the first entry or it is nothing.
        //
        // Against a record that already has history it would land behind changes that
        // already happened and claim their pay started twice. Against one with none it
        // is the only route there is: intake writes the other, and everybody already on
        // the system when this was built came in before it, with no backfill. Refusing
        // it there left HR looking at an empty pay screen with nothing they could do.
        if (request.ChangeType == SalaryChangeType.Starting && existing.Length > 0)
        {
            return SalaryChangeResult.Failed(CompensationOutcome.NotAStartingSalary);
        }

        if (existing.Any(change =>
            change.Status == SalaryChangeStatus.PendingApproval))
        {
            return SalaryChangeResult.Failed(CompensationOutcome.AlreadyPending);
        }

        DateOnly today = await tenantDay.TodayAsync(cancellationToken);
        CompensationView view = Domain.Compensation.Compensation.ViewOf(existing, today);

        // A change cannot start before the figure it replaces. Allowing it would leave
        // the history disagreeing with itself: two approved changes, and the older one
        // the one in force.
        if (view.Current is SalaryChange current
            && request.EffectiveDate < current.EffectiveDate)
        {
            return SalaryChangeResult.Failed(CompensationOutcome.EffectiveBeforeCurrent);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        SalaryChange change = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            PreviousAmount = view.Current?.NewAmount,
            PreviousPeriod = view.Current?.Period,
            NewAmount = request.NewAmount,
            Currency = request.Currency.Trim().ToUpperInvariant(),
            Period = request.Period,
            EffectiveDate = request.EffectiveDate,
            ChangeType = request.ChangeType,
            Reason = request.Reason,
            Status = SalaryChangeStatus.PendingApproval,
            RequestedByUserId = CurrentUser(),
            RequestedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.SalaryChanges.Add(change);
        await dbContext.SaveChangesAsync(cancellationToken);

        ApprovalResult review = await approvals.StartAsync(
            new StartApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.SalaryChange,
                SubjectType = Domain.Compensation.Compensation.SubjectType,
                SubjectId = change.Id,
                SubjectEmployeeId = employeeId,
                Title = TitleFor(request.ChangeType),
                Summary = SummaryOf(change),
                SignatureFileId = request.SignatureFileId,
            },
            cancellationToken);

        // Refused rather than left standing, the expense-claim reading rather than the
        // onboarding one: nothing is waiting on this except somebody's pay, and a change
        // stuck pending with no approver shows on their record as a raise in progress
        // that nobody can finish.
        if (!review.Succeeded)
        {
            dbContext.SalaryChanges.Remove(change);
            await dbContext.SaveChangesAsync(cancellationToken);

            // Which of the two it was, and the engine's own sentence. Reporting every
            // failure as "no approval chain" sent somebody to configure a chain they
            // already had, when what was missing was a signature they could have given
            // on the spot.
            return SalaryChangeResult.Failed(
                ApprovalStartFailures.NeedsSignature(review.Outcome)
                    ? CompensationOutcome.SignatureRequired
                    : CompensationOutcome.NoApprovalChain,
                review.Reason);
        }

        change.ApprovalInstanceId = review.Approval!.Id;
        change.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        IReadOnlyDictionary<Guid, string> names =
            await NamesAsync([change], cancellationToken);

        return SalaryChangeResult.Ok(Describe(change, names)!);
    }

    public async Task<SalaryChangeResult> WithdrawAsync(
        Guid employeeId,
        Guid changeId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (!await ReachesAsync(employeeId, viewer, cancellationToken))
        {
            return SalaryChangeResult.Failed(CompensationOutcome.NoEmployeeRecord);
        }

        SalaryChange? change = await dbContext.SalaryChanges
            .FirstOrDefaultAsync(
                candidate => candidate.Id == changeId
                    && candidate.EmployeeId == employeeId,
                cancellationToken);

        if (change is null)
        {
            return SalaryChangeResult.Failed(CompensationOutcome.NotFound);
        }

        if (!Domain.Compensation.Compensation.CanWithdraw(change.Status))
        {
            return SalaryChangeResult.Failed(CompensationOutcome.NotPending);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        change.Status = SalaryChangeStatus.Withdrawn;
        change.DecidedByUserId = CurrentUser();
        change.DecidedAt = now;
        change.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        // The chain goes too, or the approver keeps a request in their queue for a
        // decision nobody is waiting on. Cancelling it settles the instance, which
        // calls the observer back — and the observer finds the row already Withdrawn
        // and leaves it alone.
        if (change.ApprovalInstanceId is Guid instanceId)
        {
            await approvals.CancelAsync(
                instanceId, "Withdrawn by the requester.", cancellationToken);
        }

        IReadOnlyDictionary<Guid, string> names =
            await NamesAsync([change], cancellationToken);

        return SalaryChangeResult.Ok(Describe(change, names)!);
    }

    public async Task<SalaryChangeResult> RecordStartingAsync(
        Guid employeeId,
        decimal amount,
        string? currency,
        SalaryPeriod period,
        DateOnly effectiveDate,
        CancellationToken cancellationToken = default)
    {
        if (amount <= 0m)
        {
            return SalaryChangeResult.Failed(CompensationOutcome.AmountNotPositive);
        }

        string code = string.IsNullOrWhiteSpace(currency)
            ? await TenantCurrencyAsync(cancellationToken)
            : currency;

        // Only ever the first entry. Called from intake, and an employee who already
        // has pay recorded is being re-invited or re-imported — writing a second
        // "starting" row would put a figure before their current one and read as a
        // pay cut on the history.
        if (await dbContext.SalaryChanges
            .AsNoTracking()
            .AnyAsync(change => change.EmployeeId == employeeId, cancellationToken))
        {
            return SalaryChangeResult.Failed(CompensationOutcome.AlreadyPending);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        SalaryChange change = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            NewAmount = amount,
            Currency = code.Trim().ToUpperInvariant(),
            Period = period,
            EffectiveDate = effectiveDate,
            ChangeType = SalaryChangeType.Starting,

            // Approved on arrival, with no chain and no approver. The offer was the
            // decision; there is nobody left to ask, and leaving it pending would hide
            // the figure the company just hired somebody on.
            Status = SalaryChangeStatus.Approved,
            RequestedByUserId = CurrentUser(),
            RequestedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.SalaryChanges.Add(change);
        await dbContext.SaveChangesAsync(cancellationToken);

        IReadOnlyDictionary<Guid, string> names =
            await NamesAsync([change], cancellationToken);

        return SalaryChangeResult.Ok(Describe(change, names)!);
    }

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    // The company's own currency, for an intake that gave none. Both doors into an
    // employee record would otherwise keep a copy of this lookup.
    private async Task<string> TenantCurrencyAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return countries.Get(Domain.Common.CountryCode.Nigeria).CurrencyCode;
        }

        Domain.Common.CountryCode country = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.CountryCode)
            .FirstOrDefaultAsync(cancellationToken);

        return countries.Get(country).CurrencyCode;
    }

    private async Task<bool> ReachesAsync(
        Guid employeeId, Viewer viewer, CancellationToken cancellationToken) =>
        await reach.Of(viewer)
            .AsNoTracking()
            .AnyAsync(employee => employee.Id == employeeId, cancellationToken);

    private async Task<SalaryChange[]> ChangesAsync(
        Guid employeeId, CancellationToken cancellationToken) =>
        await dbContext.SalaryChanges
            .AsNoTracking()
            .Where(change => change.EmployeeId == employeeId)
            .ToListAsync(cancellationToken) is List<SalaryChange> rows
            ? [.. rows]
            : [];

    // Who asked and who decided, by user id. One query for the lot rather than a join
    // per row, because the same two or three people raise most of a company's changes.
    private async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(
        IEnumerable<SalaryChange> changes, CancellationToken cancellationToken)
    {
        Guid[] ids = [.. changes
            .SelectMany(change => new[] { change.RequestedByUserId, change.DecidedByUserId })
            .OfType<Guid>()
            .Distinct()];

        if (ids.Length == 0)
        {
            return new Dictionary<Guid, string>();
        }

        var rows = await dbContext.Users
            .AsNoTracking()
            .Where(user => ids.Contains(user.Id))
            .Select(user => new { user.Id, user.FirstName, user.LastName })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            row => row.Id, row => $"{row.FirstName} {row.LastName}".Trim());
    }

    private static SalaryChangeDto? Describe(
        SalaryChange? change, IReadOnlyDictionary<Guid, string> names) =>
        change is null
            ? null
            : new SalaryChangeDto
            {
                Id = change.Id,
                PreviousAmount = change.PreviousAmount,
                PreviousPeriod = change.PreviousPeriod,
                NewAmount = change.NewAmount,
                Currency = change.Currency,
                Period = change.Period,
                EffectiveDate = change.EffectiveDate,
                ChangeType = change.ChangeType,
                Reason = change.Reason,
                Status = change.Status,
                RequestedByUserId = change.RequestedByUserId,
                RequestedByName = Named(change.RequestedByUserId, names),
                RequestedAt = change.RequestedAt,
                DecidedByName = Named(change.DecidedByUserId, names),
                DecidedAt = change.DecidedAt,
                ApprovalInstanceId = change.ApprovalInstanceId,
            };

    private static string? Named(Guid? userId, IReadOnlyDictionary<Guid, string> names) =>
        userId is Guid id && names.TryGetValue(id, out string? name) ? name : null;

    private static string TitleFor(SalaryChangeType changeType) => changeType switch
    {
        SalaryChangeType.Increment => "Salary increment",
        SalaryChangeType.Promotion => "Promotion salary",
        SalaryChangeType.Adjustment => "Salary adjustment",
        _ => "Starting salary",
    };

    // The figures, not the names: the register already shows whose record it is, and
    // the approver is deciding on the money.
    private static string SummaryOf(SalaryChange change)
    {
        string period = change.Period == SalaryPeriod.Monthly ? "per month" : "per year";
        string moving = change.PreviousAmount is decimal was
            ? $"{was:N2} → {change.NewAmount:N2}"
            : $"{change.NewAmount:N2}";

        return $"{change.Currency} {moving} {period} · from {change.EffectiveDate:yyyy-MM-dd}";
    }
}
