using Microsoft.EntityFrameworkCore;
using Motee.Domain.Attendance;
using Motee.Domain.Leave;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Leave;

// Which scheme covers each of a set of employees on a day, with the facts the
// entitlement maths needs about them.
//
// Its own class because the balance engine asks this for a page of employees at once
// and the scheme screen asks it for one. Resolved in three queries for any number of
// people rather than per employee: a page of 50 balances would otherwise be 150 round
// trips, and the register is the screen anybody opens first.
internal sealed class LeaveSchemeResolver(MoteeDbContext dbContext)
{
    public async Task<LeaveSchemeCoverage> ForAsync(
        IReadOnlyList<Guid> employeeIds,
        DateOnly on,
        CancellationToken cancellationToken = default)
    {
        if (employeeIds.Count == 0)
        {
            return LeaveSchemeCoverage.Empty;
        }

        // Every enrolment of theirs, not only the ones open today: CoveringOn decides
        // which applies, and asking the database for "effective_from <= on and
        // (effective_to is null or >= on)" twice — here and in the domain rule — is how
        // the two come to disagree about an overlap.
        List<LeaveSchemeEnrolment> enrolments = await dbContext.LeaveSchemeEnrolments
            .AsNoTracking()
            .Where(enrolment => employeeIds.Contains(enrolment.EmployeeId))
            .ToListAsync(cancellationToken);

        if (enrolments.Count == 0)
        {
            return LeaveSchemeCoverage.Empty;
        }

        Dictionary<Guid, Guid> covering = [];

        foreach (Guid employeeId in employeeIds)
        {
            LeaveSchemeEnrolment? held = LeaveSchemes.CoveringOn(
                enrolments.Where(enrolment => enrolment.EmployeeId == employeeId), on);

            if (held is not null)
            {
                covering[employeeId] = held.SchemeId;
            }
        }

        if (covering.Count == 0)
        {
            return LeaveSchemeCoverage.Empty;
        }

        List<Guid> schemeIds = [.. covering.Values.Distinct()];

        // Archived schemes included on purpose. Somebody enrolled on one still has the
        // terms it sets until they are moved, and dropping it here would silently fall
        // them back to the policy — a different allowance, with nothing on screen to
        // say why it changed.
        Dictionary<Guid, LeaveScheme> schemes = await dbContext.LeaveSchemes
            .AsNoTracking()
            .Where(scheme => schemeIds.Contains(scheme.Id))
            .ToDictionaryAsync(scheme => scheme.Id, cancellationToken);

        Dictionary<Guid, LeaveSchemeEmployee> people =
            await PeopleAsync([.. covering.Keys], cancellationToken);

        return new LeaveSchemeCoverage
        {
            Covering = covering,
            Schemes = schemes,
            People = people,
        };
    }

    // The employee facts the pro-rata and the eligibility rules read: when they
    // started, the week they work, and which employment type they are on.
    private async Task<Dictionary<Guid, LeaveSchemeEmployee>> PeopleAsync(
        IReadOnlyList<Guid> employeeIds,
        CancellationToken cancellationToken)
    {
        var rows = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .Select(employee => new
            {
                employee.Id,
                employee.StartDate,
                employee.EmploymentType,
                employee.WorkScheduleId,
            })
            .ToListAsync(cancellationToken);

        List<Guid> scheduleIds =
            [.. rows.Where(row => row.WorkScheduleId != null)
                .Select(row => row.WorkScheduleId!.Value)
                .Distinct()];

        // Loaded whole rather than projected: Days is jsonb behind a value converter, so
        // selecting into an anonymous type does not reach the column.
        Dictionary<Guid, WorkSchedule> schedules = scheduleIds.Count == 0
            ? []
            : await dbContext.WorkSchedules
                .AsNoTracking()
                .Where(schedule => scheduleIds.Contains(schedule.Id))
                .ToDictionaryAsync(schedule => schedule.Id, cancellationToken);

        // The employee carries the employment type as a kind, while a scheme names the
        // configured types by id. Matched through the config, so a scheme restricted to
        // "Contractor" covers whoever is recorded as one.
        //
        // Grouped here rather than in SQL: Postgres has no min(uuid), so asking the
        // database for one config per kind fails outright. There are a handful of these
        // rows per tenant, so the whole list costs nothing.
        var kinds = await dbContext.EmploymentTypeConfigs
            .AsNoTracking()
            .Where(config => config.Kind != null && config.IsActive)
            .OrderBy(config => config.Name)
            .Select(config => new { Kind = config.Kind!.Value, config.Id })
            .ToListAsync(cancellationToken);

        Dictionary<EmploymentType, Guid> configs = kinds
            .GroupBy(row => row.Kind)
            .ToDictionary(group => group.Key, group => group.First().Id);

        Dictionary<Guid, LeaveSchemeEmployee> people = [];

        foreach (var row in rows)
        {
            WorkSchedule? schedule = row.WorkScheduleId is Guid scheduleId
                ? schedules.GetValueOrDefault(scheduleId)
                : null;

            people[row.Id] = new LeaveSchemeEmployee
            {
                // No start date means nothing has been pro-rated for them yet, and
                // today is the least wrong answer: it makes them a joiner with no
                // service rather than somebody with decades of it.
                StartDate = row.StartDate ?? DateOnly.FromDateTime(DateTime.UtcNow),
                EmploymentTypeId = row.EmploymentType is EmploymentType kind
                    ? configs.GetValueOrDefault(kind)
                    : null,
                DaysPerWeek = schedule is null ? 5m : schedule.Days.Count,
                WeeklyHours = schedule is null ? 37.5m : WorkSchedules.WeeklyHours(schedule),
            };
        }

        return people;
    }
}

internal sealed record LeaveSchemeCoverage
{
    public static readonly LeaveSchemeCoverage Empty = new()
    {
        Covering = new Dictionary<Guid, Guid>(),
        Schemes = new Dictionary<Guid, LeaveScheme>(),
        People = new Dictionary<Guid, LeaveSchemeEmployee>(),
    };

    // Employee id to the scheme covering them on the day asked about. An employee who
    // is on none is simply absent, which is what makes the policy answer for them.
    public required IReadOnlyDictionary<Guid, Guid> Covering { get; init; }

    public required IReadOnlyDictionary<Guid, LeaveScheme> Schemes { get; init; }

    public required IReadOnlyDictionary<Guid, LeaveSchemeEmployee> People { get; init; }

    public LeaveScheme? SchemeOf(Guid employeeId) =>
        Covering.TryGetValue(employeeId, out Guid schemeId)
            ? Schemes.GetValueOrDefault(schemeId)
            : null;

    public LeaveSchemeEmployee? PersonOf(Guid employeeId) => People.GetValueOrDefault(employeeId);

    // The scheme's rule for one leave type, or null — which is not zero. A scheme
    // silent on study leave has no opinion on it, and the policy default answers
    // instead; zero would mean "this scheme grants none", cancelling an entitlement the
    // tenant still has.
    public LeaveSchemeEntitlement? EntitlementFor(Guid employeeId, Guid leaveTypeId) =>
        SchemeOf(employeeId) is LeaveScheme scheme
            ? LeaveSchemes.EntitlementFor(scheme, leaveTypeId)
            : null;
}
