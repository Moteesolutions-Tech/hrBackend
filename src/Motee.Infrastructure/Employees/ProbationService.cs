using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Employees;

internal sealed class ProbationService(
    MoteeDbContext dbContext,
    Authorization.EmployeeReach reach,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    TimeProvider timeProvider) : IProbationService
{
    public async Task<ProbationDto?> GetAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default) =>
        await reach.ReachesAsync(viewer, employeeId, cancellationToken)
            ? await ReadAsync(employeeId, cancellationToken)
            : null;

    public async Task<ProbationResult> ExtendAsync(
        Viewer viewer,
        Guid employeeId,
        ExtendProbationRequest request,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        // Out of reach answers the same as not employed here, on purpose: somebody the
        // caller cannot see is somebody they cannot be told about either way.
        if (employee is null
            || !await reach.ReachesAsync(viewer, employeeId, cancellationToken))
        {
            return ProbationResult.Failed(ProbationRefusal.EmployeeNotFound);
        }

        // Somebody already confirmed in post has no probation to extend. Recording one
        // against them would put them back under review by a side door, and no screen
        // would show it had happened.
        if (employee.Status != EmployeeStatus.Probation)
        {
            return ProbationResult.Failed(ProbationRefusal.NotOnProbation);
        }

        DateOnly? currentEnd = await EndAsync(employee, cancellationToken);

        ProbationRefusal refusal = Probation.Check(
            employee.StartDate, currentEnd, request.NewEndDate, request.Reason);

        if (refusal != ProbationRefusal.None)
        {
            return ProbationResult.Failed(refusal);
        }

        dbContext.ProbationExtensions.Add(new ProbationExtension
        {
            Id = Guid.NewGuid(),
            TenantId = employee.TenantId,
            EmployeeId = employeeId,

            // Copied in rather than derived back later: changing the company's probation
            // length must not rewrite what this extension says it extended.
            PreviousEndDate = currentEnd,
            NewEndDate = request.NewEndDate,
            Reason = request.Reason.Trim(),
            DecidedByUserId = Guid.TryParse(requestContext.UserId, out Guid userId)
                ? userId
                : null,
            CreatedAt = timeProvider.GetUtcNow(),
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProbationResult.Ok((await ReadAsync(employeeId, cancellationToken))!);
    }

    private async Task<ProbationDto?> ReadAsync(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return null;
        }

        EmploymentTypeConfig? config = await ConfigAsync(employee.EmploymentType, cancellationToken);

        List<ProbationExtension> extensions = await dbContext.ProbationExtensions
            .AsNoTracking()
            .Where(extension => extension.EmployeeId == employeeId)
            .OrderByDescending(extension => extension.NewEndDate)
            .ThenByDescending(extension => extension.CreatedAt)
            .ToListAsync(cancellationToken);

        DateOnly? baseline = Probation.BaselineEnd(
            employee.StartDate, config?.ProbationMonths ?? 0);

        DateOnly? end = extensions.Count > 0 ? extensions[0].NewEndDate : baseline;

        List<Guid> actors =
            [.. extensions.Select(extension => extension.DecidedByUserId).OfType<Guid>().Distinct()];

        Dictionary<Guid, string> names = actors.Count == 0
            ? []
            : await dbContext.Users
                .AsNoTracking()
                .Where(user => actors.Contains(user.Id)
                    && dbContext.TenantMemberships.Any(membership =>
                        membership.UserId == user.Id
                        && membership.TenantId == currentTenant.TenantId))
                .ToDictionaryAsync(
                    user => user.Id,
                    user => user.FirstName + " " + user.LastName,
                    cancellationToken);

        DateOnly today = await TodayAsync(cancellationToken);

        return new ProbationDto
        {
            EmployeeId = employee.Id,
            EmployeeName = $"{employee.FirstName} {employee.LastName}",
            StartDate = employee.StartDate,
            BaselineEndDate = baseline,
            EndDate = end,
            OnProbation = Probation.IsOn(end, today),
            DaysRemaining = end is DateOnly ends ? ends.DayNumber - today.DayNumber : null,
            ReviewRequired = config?.ProbationReviewRequired ?? false,
            Extensions =
            [
                .. extensions.Select(extension => new ProbationExtensionDto
                {
                    Id = extension.Id,
                    PreviousEndDate = extension.PreviousEndDate,
                    NewEndDate = extension.NewEndDate,
                    Reason = extension.Reason,
                    DecidedByUserId = extension.DecidedByUserId,
                    DecidedBy = extension.DecidedByUserId is Guid actor
                        ? names.GetValueOrDefault(actor)
                        : null,
                    CreatedAt = extension.CreatedAt,
                }),
            ],
        };
    }

    // The date in force right now, for the guard. Read from the extensions rather than
    // from the DTO so the check does not depend on a projection.
    private async Task<DateOnly?> EndAsync(Employee employee, CancellationToken cancellationToken)
    {
        DateOnly? latest = await dbContext.ProbationExtensions
            .AsNoTracking()
            .Where(extension => extension.EmployeeId == employee.Id)
            .OrderByDescending(extension => extension.NewEndDate)
            .Select(extension => (DateOnly?)extension.NewEndDate)
            .FirstOrDefaultAsync(cancellationToken);

        EmploymentTypeConfig? config = await ConfigAsync(
            employee.EmploymentType, cancellationToken);

        return Probation.EndOf(employee.StartDate, config?.ProbationMonths ?? 0, latest);
    }

    // The active config for this employment type, by name, matching how the sickness
    // reader picks one: a company can hold more than one row for a kind, and both
    // readers have to land on the same one or the two screens disagree.
    private async Task<EmploymentTypeConfig?> ConfigAsync(
        EmploymentType? kind,
        CancellationToken cancellationToken) =>
        kind is EmploymentType type
            ? await dbContext.EmploymentTypeConfigs
                .AsNoTracking()
                .Where(config => config.Kind == type && config.IsActive)
                .OrderBy(config => config.Name)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

    // The company's own date. Whether somebody is still on probation turns over at
    // midnight where they work, not at midnight UTC.
    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return TenantClock.DayOf(timeProvider.GetUtcNow(), null);
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }
}
