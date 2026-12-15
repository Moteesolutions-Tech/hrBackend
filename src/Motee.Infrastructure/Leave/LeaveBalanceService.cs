using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Leave;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Leave;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Leave;

internal sealed class LeaveBalanceService(
    MoteeDbContext dbContext,
    LeaveYearResolver leaveYears,
    LeaveSchemeResolver leaveSchemes,
    IRequestContext requestContext,
    ICurrentTenant currentTenant,
    Authorization.EmployeeReach reach,
    TimeProvider timeProvider) : ILeaveBalanceService
{
    public async Task<LeaveBalanceDto?> ForAsync(
        Guid employeeId,
        Guid leaveTypeId,
        DateOnly? asAt = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LeaveBalanceDto> balances = await BuildAsync(
            [employeeId], leaveTypeId, asAt, cancellationToken);

        return balances.FirstOrDefault();
    }

    public async Task<IReadOnlyList<LeaveBalanceDto>?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        DateOnly? asAt = null,
        CancellationToken cancellationToken = default) =>

        // Null for somebody out of reach. Keyed by employee id rather than a record id,
        // which made this the same hole with a different key: an ordinary employee
        // could read any colleague's entitlement and what they had left.
        await reach.ReachesAsync(viewer, employeeId, cancellationToken)
            ? await BuildAsync([employeeId], null, asAt, cancellationToken)
            : null;

    public async Task<PagedResult<LeaveBalanceDto>> ListAsync(
        LeaveBalanceQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        IQueryable<Domain.Employees.Employee> people = dbContext.Employees
            .Where(employee => employee.Status != Domain.Employees.EmployeeStatus.Deleted);

        // This register is built from the employee list outright, so the reach applies
        // to the people rather than to a row that points at them.
        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.IdsOf(viewer);

            people = people.Where(employee => reachable.Contains(employee.Id));
        }

        if (query.DepartmentId is Guid departmentId)
        {
            people = people.Where(employee => employee.DepartmentId == departmentId);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string term = $"%{query.Search.Trim()}%";

            people = people.Where(employee =>
                EF.Functions.ILike(employee.FirstName + " " + employee.LastName, term)
                || EF.Functions.ILike(employee.Email, term));
        }

        int total = await people.CountAsync(cancellationToken);

        // Paged by person, not by balance row. A page of twenty-five people showing six
        // leave types each is what the screen wants; paging the product of the two would
        // split somebody's balances across two pages.
        List<Guid> page = await people
            .OrderBy(employee => employee.FirstName)
            .ThenBy(employee => employee.LastName)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .Select(employee => employee.Id)
            .ToListAsync(cancellationToken);

        return new PagedResult<LeaveBalanceDto>
        {
            Items = await BuildAsync(page, query.LeaveTypeId, query.AsAt, cancellationToken),
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<LeaveAdjustmentResult> AdjustAsync(
        LeaveAdjustmentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Days == 0m)
        {
            return LeaveAdjustmentResult.Failed(LeaveAdjustmentOutcome.NoChange);
        }

        bool employeeExists = await dbContext.Employees
            .AnyAsync(employee => employee.Id == request.EmployeeId, cancellationToken);

        if (!employeeExists)
        {
            return LeaveAdjustmentResult.Failed(LeaveAdjustmentOutcome.NotFound);
        }

        bool typeExists = await dbContext.LeaveTypes
            .AnyAsync(type => type.Id == request.LeaveTypeId && type.IsActive, cancellationToken);

        if (!typeExists)
        {
            return LeaveAdjustmentResult.Failed(LeaveAdjustmentOutcome.UnknownLeaveType);
        }

        DateOnly asAt = request.AsAt ?? Today();
        LeaveYear year = await leaveYears.ForAsync(asAt, cancellationToken);

        dbContext.LeaveAdjustments.Add(new LeaveAdjustment
        {
            Id = Guid.NewGuid(),
            EmployeeId = request.EmployeeId,
            LeaveTypeId = request.LeaveTypeId,
            LeaveYearStart = year.Start,
            Days = request.Days,
            Reason = request.Reason.Trim(),
            CreatedByUserId = CurrentUser(),
            CreatedAt = timeProvider.GetUtcNow(),
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        LeaveBalanceDto? balance = await ForAsync(
            request.EmployeeId, request.LeaveTypeId, asAt, cancellationToken);

        return balance is null
            ? LeaveAdjustmentResult.Failed(LeaveAdjustmentOutcome.NotFound)
            : LeaveAdjustmentResult.Ok(balance);
    }

    public async Task<IReadOnlyList<LeaveAdjustmentDto>?> AdjustmentsAsync(
        Viewer viewer,
        Guid employeeId,
        DateOnly? asAt = null,
        CancellationToken cancellationToken = default)
    {
        if (!await reach.ReachesAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        LeaveYear year = await leaveYears.ForAsync(asAt ?? Today(), cancellationToken);

        List<LeaveAdjustment> entries = await dbContext.LeaveAdjustments
            .AsNoTracking()
            .Where(adjustment => adjustment.EmployeeId == employeeId
                && adjustment.LeaveYearStart == year.Start)

            // Newest first: the most recent change is the one somebody querying their
            // balance is asking about.
            .OrderByDescending(adjustment => adjustment.CreatedAt)
            .ToListAsync(cancellationToken);

        if (entries.Count == 0)
        {
            return [];
        }

        Dictionary<Guid, string> types = await dbContext.LeaveTypes
            .AsNoTracking()
            .Where(type => entries.Select(entry => entry.LeaveTypeId).Contains(type.Id))
            .ToDictionaryAsync(type => type.Id, type => type.Name, cancellationToken);

        // Read off the account rather than the employee directory, because an owner who
        // was never added as an employee can still adjust somebody's leave, and
        // "adjusted by nobody" is a worse answer than their name.
        //
        // Filtered by membership of this tenant explicitly: ApplicationUser is not
        // ITenantScoped, so no query filter applies and an unfiltered read by id would
        // reach another company's users.
        List<Guid> actors =
        [
            .. entries.Select(entry => entry.CreatedByUserId).OfType<Guid>().Distinct(),
        ];

        Dictionary<Guid, string> names = await dbContext.Users
            .AsNoTracking()
            .Where(user => actors.Contains(user.Id)
                && dbContext.TenantMemberships.Any(membership =>
                    membership.UserId == user.Id
                    && membership.TenantId == currentTenant.TenantId))
            .ToDictionaryAsync(
                user => user.Id,
                user => user.FirstName + " " + user.LastName,
                cancellationToken);

        return
        [
            .. entries.Select(entry => new LeaveAdjustmentDto
            {
                Id = entry.Id,
                LeaveTypeId = entry.LeaveTypeId,
                LeaveTypeName = types.TryGetValue(entry.LeaveTypeId, out string? name)
                    ? name
                    : "Unknown",
                Days = entry.Days,
                Reason = entry.Reason,
                AddedBy = entry.CreatedByUserId is Guid actor
                    && names.TryGetValue(actor, out string? who)
                    && !string.IsNullOrWhiteSpace(who)
                        ? who
                        : null,
                AddedAt = entry.CreatedAt,
                LeaveYearStart = entry.LeaveYearStart,
            }),
        ];
    }

    // One pass over a set of people, in four queries rather than four per person per
    // leave type. The HR balances tab is the densest screen in the product — a company of
    // 200 with six leave types is 1,200 rows, and a query each would be unusable.
    private async Task<IReadOnlyList<LeaveBalanceDto>> BuildAsync(
        IReadOnlyList<Guid> employeeIds,
        Guid? leaveTypeId,
        DateOnly? asAt,
        CancellationToken cancellationToken)
    {
        if (employeeIds.Count == 0)
        {
            return [];
        }

        DateOnly on = asAt ?? Today();
        LeaveYear year = await leaveYears.ForAsync(on, cancellationToken);

        List<PolicyRow> policies = await dbContext.LeavePolicies
            .AsNoTracking()
            .Where(policy => policy.IsActive
                && (leaveTypeId == null || policy.LeaveTypeId == leaveTypeId))
            .Join(
                dbContext.LeaveTypes.Where(type => type.IsActive),
                policy => policy.LeaveTypeId,
                type => type.Id,
                (policy, type) => new PolicyRow
                {
                    LeaveTypeId = type.Id,
                    LeaveTypeName = type.Name,
                    Sequence = type.Sequence,
                    DaysPerYear = policy.DaysPerYear,
                    AccruesMonthly = policy.AccruesMonthly,
                    CarryOverExpiryMonths = policy.CarryOverExpiryMonths,
                })
            .OrderBy(row => row.Sequence)
            .ToListAsync(cancellationToken);

        if (policies.Count == 0)
        {
            return [];
        }

        List<PersonRow> people = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .Select(employee => new PersonRow
            {
                Id = employee.Id,
                Name = employee.FirstName + " " + employee.LastName,
                StartDate = employee.StartDate,
                DepartmentName = dbContext.Departments
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        // Booked days, split by whether they are certain. Grouped in the database: this
        // is the sum the whole feature turns on, and pulling every request back to add
        // them up in memory would be the one query that does not scale.
        var booked = await dbContext.LeaveRequests
            .AsNoTracking()
            .Where(request => employeeIds.Contains(request.EmployeeId)
                && request.LeaveYearStart == year.Start
                && (request.Status == LeaveRequestStatus.Approved
                    || request.Status == LeaveRequestStatus.Pending))
            .GroupBy(request => new { request.EmployeeId, request.LeaveTypeId, request.Status })
            .Select(group => new
            {
                group.Key.EmployeeId,
                group.Key.LeaveTypeId,
                group.Key.Status,
                Days = group.Sum(request => request.TotalDays),
            })
            .ToListAsync(cancellationToken);

        var adjustments = await dbContext.LeaveAdjustments
            .AsNoTracking()
            .Where(adjustment => employeeIds.Contains(adjustment.EmployeeId)
                && adjustment.LeaveYearStart == year.Start)
            .GroupBy(adjustment => new { adjustment.EmployeeId, adjustment.LeaveTypeId })
            .Select(group => new
            {
                group.Key.EmployeeId,
                group.Key.LeaveTypeId,
                Days = group.Sum(adjustment => adjustment.Days),
            })
            .ToListAsync(cancellationToken);

        List<LeaveCarryOver> carried = await dbContext.LeaveCarryOvers
            .AsNoTracking()
            .Where(carry => employeeIds.Contains(carry.EmployeeId)
                && carry.LeaveYearStart == year.Start)
            .ToListAsync(cancellationToken);

        // Which scheme covers each of them, if any. The scheme owns the allowance where
        // somebody is enrolled on one and it has something to say about the leave type;
        // the policy's DaysPerYear answers for everybody else, which is what leaves a
        // tenant who has never made a scheme working exactly as before.
        LeaveSchemeCoverage coverage =
            await leaveSchemes.ForAsync(employeeIds, on, cancellationToken);

        // The type service increments belong to. Annual leave alone: applied to every
        // type, a long server's maternity entitlement would grow with their time at the
        // company, which is not a thing any scheme says.
        Guid? annualTypeId = await dbContext.LeaveTypes
            .AsNoTracking()
            .Where(type => type.Code == "annual")
            .Select(type => (Guid?)type.Id)
            .FirstOrDefaultAsync(cancellationToken);

        List<LeaveBalanceDto> results = [];

        foreach (PersonRow person in people.OrderBy(row => row.Name))
        {
            foreach (PolicyRow policy in policies)
            {
                decimal used = booked
                    .Where(row => row.EmployeeId == person.Id
                        && row.LeaveTypeId == policy.LeaveTypeId
                        && row.Status == LeaveRequestStatus.Approved)
                    .Sum(row => row.Days);

                decimal pending = booked
                    .Where(row => row.EmployeeId == person.Id
                        && row.LeaveTypeId == policy.LeaveTypeId
                        && row.Status == LeaveRequestStatus.Pending)
                    .Sum(row => row.Days);

                decimal adjusted = adjustments
                    .Where(row => row.EmployeeId == person.Id
                        && row.LeaveTypeId == policy.LeaveTypeId)
                    .Sum(row => row.Days);

                LeaveCarryOver? carry = carried.FirstOrDefault(row =>
                    row.EmployeeId == person.Id && row.LeaveTypeId == policy.LeaveTypeId);

                Allowance allowance = AllowanceFor(
                    coverage, person, policy, year, on, annualTypeId);

                decimal carriedOver = carry?.Days ?? 0m;

                decimal carriedAvailable = LeaveEntitlement.CarriedOverAvailable(
                    carriedOver, year, allowance.CarryOverExpiryMonths, on);

                results.Add(new LeaveBalanceDto
                {
                    EmployeeId = person.Id,
                    EmployeeName = person.Name,
                    DepartmentName = person.DepartmentName,
                    LeaveTypeId = policy.LeaveTypeId,
                    LeaveTypeName = policy.LeaveTypeName,
                    Entitlement = allowance.Entitlement,
                    Accrued = allowance.Accrued,
                    CarriedOver = carriedOver,
                    CarriedOverAvailable = carriedAvailable,
                    CarryOverExpiresOn = carry?.ExpiresOn,
                    Used = used,
                    Pending = pending,
                    Adjustments = adjusted,
                    Available = LeaveEntitlement.Available(
                        allowance.Accrued, carriedAvailable, used, pending, adjusted),
                    LeaveYearLabel = year.Label,
                    LeaveYearStart = year.Start,
                });
            }
        }

        return results;
    }

    // What one person is entitled to for one leave type, and how much of it has built
    // up — from their scheme where they are on one that mentions the type, and from the
    // policy otherwise.
    //
    // The two paths are deliberately not merged. The policy's accrual is a flag and a
    // single days-per-year figure; the scheme's is a unit, a part-time ratio, a service
    // band and a joiner pro-rata. A single expression covering both would be shorter
    // and would hide which rule produced a number somebody is querying.
    private static Allowance AllowanceFor(
        LeaveSchemeCoverage coverage,
        PersonRow person,
        PolicyRow policy,
        LeaveYear year,
        DateOnly on,
        Guid? annualTypeId)
    {
        LeaveScheme? scheme = coverage.SchemeOf(person.Id);
        LeaveSchemeEntitlement? rule = coverage.EntitlementFor(person.Id, policy.LeaveTypeId);
        LeaveSchemeEmployee? schemeEmployee = coverage.PersonOf(person.Id);

        // A scheme silent on this leave type has no opinion on it, so the policy
        // answers for that type alone. Read as "this scheme grants none", enrolling
        // somebody on an annual-leave scheme would cancel their sick leave.
        if (scheme is null || rule is null || schemeEmployee is null)
        {
            // A policy that grants the year up front is not accrual — somebody with 25
            // days has 25 in January, and pro-rating them would be inventing a rule the
            // company did not set.
            return new Allowance
            {
                Entitlement = policy.DaysPerYear,
                Accrued = policy.AccruesMonthly
                    ? LeaveEntitlement.AccruedBy(policy.DaysPerYear, year, on, person.StartDate)
                    : policy.DaysPerYear,
                CarryOverExpiryMonths = policy.CarryOverExpiryMonths,
            };
        }

        // Entitled to nothing yet rather than to an allowance they cannot book against:
        // a waiting period unserved, or an employment type the scheme does not cover.
        if (LeaveEntitlements.IneligibleBecause(scheme, schemeEmployee, on) is not null)
        {
            return new Allowance
            {
                Entitlement = 0m,
                Accrued = 0m,
                CarryOverExpiryMonths = rule.CarryOverExpiryMonths,
            };
        }

        // The company's leave year, not the scheme's own month. Requests and carry-over
        // rows are filed against the company year, and a scheme measuring over a
        // different twelve months would hand out days that never line up with the ones
        // spent out of them — which is why a scheme whose year disagrees is refused
        // outright when it is saved.
        decimal raw = LeaveEntitlements.Allowance(
            scheme,
            rule,
            schemeEmployee,
            year.Start,
            on,
            withServiceIncrements: annualTypeId == policy.LeaveTypeId);

        decimal entitlement = LeaveEntitlements.HalfDay(raw);

        return new Allowance
        {
            Entitlement = entitlement,
            Accrued = rule.Accrual == AccrualMethod.Monthly
                ? LeaveEntitlements.AccruedFrom(raw, schemeEmployee, year.Start, on)
                : entitlement,
            CarryOverExpiryMonths = rule.CarryOverExpiryMonths,
        };
    }

    private DateOnly Today() => DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    // The three figures that differ depending on whether a scheme or the policy
    // answered, kept together so the caller cannot take one from each.
    private sealed record Allowance
    {
        public required decimal Entitlement { get; init; }

        public required decimal Accrued { get; init; }

        public required int CarryOverExpiryMonths { get; init; }
    }

    private sealed record PolicyRow
    {
        public Guid LeaveTypeId { get; init; }

        public string LeaveTypeName { get; init; } = string.Empty;

        public int Sequence { get; init; }

        public decimal DaysPerYear { get; init; }

        public bool AccruesMonthly { get; init; }

        public int CarryOverExpiryMonths { get; init; }
    }

    private sealed record PersonRow
    {
        public Guid Id { get; init; }

        public string Name { get; init; } = string.Empty;

        public DateOnly? StartDate { get; init; }

        public string? DepartmentName { get; init; }
    }
}
