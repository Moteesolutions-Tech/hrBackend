using Microsoft.EntityFrameworkCore;
using Motee.Application.Attendance;
using Motee.Domain.Attendance;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Attendance;

internal sealed class WorkScheduleService(
    MoteeDbContext dbContext,
    EmployeeReach reach,
    TimeProvider timeProvider) : IWorkScheduleService
{
    public async Task<IReadOnlyList<WorkScheduleDto>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        List<WorkSchedule> schedules = await dbContext.WorkSchedules
            .AsNoTracking()

            // The company's shared patterns. Somebody's own hours are not a pattern
            // anybody can be put on, and listing them here is what turned the list of
            // patterns into a list of employees.
            .Where(schedule => schedule.OwnerEmployeeId == null)

            // Default first: it is the one most people are on and the one a company
            // edits most, so it should not be alphabetised into the middle.
            .OrderByDescending(schedule => schedule.IsDefault)
            .ThenBy(schedule => schedule.Name)
            .ToListAsync(cancellationToken);

        return await WithCountsAsync(schedules, cancellationToken);
    }

    public async Task<IReadOnlyList<WorkScheduleDto>> ChoicesAsync(
        CancellationToken cancellationToken = default)
    {
        List<WorkSchedule> schedules = await dbContext.WorkSchedules
            .AsNoTracking()
            .Where(schedule => schedule.OwnerEmployeeId == null && schedule.IsActive)
            .OrderByDescending(schedule => schedule.IsDefault)
            .ThenBy(schedule => schedule.Name)
            .ToListAsync(cancellationToken);

        return [.. schedules.Select(schedule => Describe(schedule, 0))];
    }

    public async Task<WorkScheduleDto?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        WorkSchedule? schedule = await dbContext.WorkSchedules
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        return schedule is null
            ? null
            : (await WithCountsAsync([schedule], cancellationToken))[0];
    }

    public async Task<WorkScheduleDto?> EffectiveForAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        Guid? assigned = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.WorkScheduleId)
            .FirstOrDefaultAsync(cancellationToken);

        // Their own, if it is still active. A deactivated schedule falls through to
        // the default rather than leaving somebody judged against hours the company
        // has retired — which would be invisible, because the row still reads fine.
        if (assigned is Guid scheduleId)
        {
            WorkSchedule? own = await dbContext.WorkSchedules
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    schedule => schedule.Id == scheduleId && schedule.IsActive,
                    cancellationToken);

            if (own is not null)
            {
                return Describe(own, assignedCount: 0);
            }
        }

        WorkSchedule? fallback = await dbContext.WorkSchedules
            .AsNoTracking()
            .FirstOrDefaultAsync(schedule => schedule.IsDefault, cancellationToken);

        // AssignedCount is left at zero rather than counted. This answers "which hours
        // is this person held to", and attendance asks it per employee per day — a
        // count nobody reads is not worth a query on that path.
        return fallback is null ? null : Describe(fallback, assignedCount: 0);
    }

    public async Task<WorkScheduleResult> CreateAsync(
        WorkScheduleRequest request,
        CancellationToken cancellationToken = default)
    {
        if (Validate(request) is WorkScheduleOutcome problem)
        {
            return WorkScheduleResult.Failed(problem);
        }

        string name = request.Name.Trim();

        if (await dbContext.WorkSchedules.AnyAsync(
                schedule => schedule.Name == name && schedule.OwnerEmployeeId == null,
                cancellationToken))
        {
            return WorkScheduleResult.Failed(WorkScheduleOutcome.DuplicateName);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        WorkSchedule created = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Days = Days(request),
            BreakMinutes = request.BreakMinutes,
            GraceMinutes = request.GraceMinutes,

            // Never by creation. The default moves deliberately, through its own call,
            // so adding a night shift cannot quietly change what every new hire is
            // held to.
            IsDefault = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.WorkSchedules.Add(created);
        await dbContext.SaveChangesAsync(cancellationToken);

        return WorkScheduleResult.Ok((await GetAsync(created.Id, cancellationToken))!);
    }

    public async Task<WorkScheduleResult> UpdateAsync(
        Guid id,
        WorkScheduleRequest request,
        CancellationToken cancellationToken = default)
    {
        WorkSchedule? schedule = await dbContext.WorkSchedules
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (schedule is null)
        {
            return WorkScheduleResult.Failed(WorkScheduleOutcome.NotFound);
        }

        // Renaming or reshaping somebody's own hours goes through their own record,
        // where the employee is known and the change can be narrowed to whoever may see
        // them. Through here it would be an edit to a pattern with no reach check.
        if (schedule.OwnerEmployeeId is not null)
        {
            return WorkScheduleResult.Failed(WorkScheduleOutcome.PersonalSchedule);
        }

        if (Validate(request) is WorkScheduleOutcome problem)
        {
            return WorkScheduleResult.Failed(problem);
        }

        string name = request.Name.Trim();

        if (await dbContext.WorkSchedules.AnyAsync(
                candidate => candidate.Name == name
                    && candidate.OwnerEmployeeId == null
                    && candidate.Id != id,
                cancellationToken))
        {
            return WorkScheduleResult.Failed(WorkScheduleOutcome.DuplicateName);
        }

        schedule.Name = name;
        schedule.Days = Days(request);
        schedule.BreakMinutes = request.BreakMinutes;
        schedule.GraceMinutes = request.GraceMinutes;
        schedule.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return WorkScheduleResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    public async Task<WorkScheduleOutcome> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        WorkSchedule? schedule = await dbContext.WorkSchedules
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (schedule is null)
        {
            return WorkScheduleOutcome.NotFound;
        }

        // Something has to catch the next hire.
        if (schedule.IsDefault)
        {
            return WorkScheduleOutcome.IsDefault;
        }

        // Somebody's own hours are taken away by moving them onto a pattern, not by
        // deleting the row under them — which would leave them on a schedule id that
        // resolves to nothing.
        if (schedule.OwnerEmployeeId is not null)
        {
            return WorkScheduleOutcome.PersonalSchedule;
        }

        // Refused rather than cascading them onto the default. Moving people between
        // schedules changes what counts as late for them, and doing that as a side
        // effect of a delete is a change nobody would find afterwards.
        if (await dbContext.Employees.AnyAsync(
                employee => employee.WorkScheduleId == id, cancellationToken))
        {
            return WorkScheduleOutcome.InUse;
        }

        dbContext.WorkSchedules.Remove(schedule);
        await dbContext.SaveChangesAsync(cancellationToken);

        return WorkScheduleOutcome.Succeeded;
    }

    public async Task<WorkScheduleOutcome> MakeDefaultAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        WorkSchedule? incoming = await dbContext.WorkSchedules
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (incoming is null)
        {
            return WorkScheduleOutcome.NotFound;
        }

        if (incoming.IsDefault)
        {
            return WorkScheduleOutcome.Succeeded;
        }

        // The default catches everybody with no choice recorded, so it cannot be hours
        // belonging to one person — every new hire would be put on Ada's week.
        if (incoming.OwnerEmployeeId is not null)
        {
            return WorkScheduleOutcome.PersonalSchedule;
        }

        // Cleared before it is set. A unique index allows one default per tenant, so
        // setting the new one first fails on the old — and the two writes have to be
        // one transaction either way, or a crash between them leaves a company with
        // no default and every new hire unjudgeable.
        List<WorkSchedule> current = await dbContext.WorkSchedules
            .Where(schedule => schedule.IsDefault)
            .ToListAsync(cancellationToken);

        foreach (WorkSchedule schedule in current)
        {
            schedule.IsDefault = false;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        incoming.IsDefault = true;

        // The default is what catches everybody with no choice recorded, so it cannot
        // be one the company has retired.
        incoming.IsActive = true;
        incoming.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return WorkScheduleOutcome.Succeeded;
    }

    public async Task<WorkScheduleOutcome> AssignAsync(
        Guid employeeId,
        Guid? scheduleId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // Narrowed as well as permissioned. Asked of the viewer's own register rather
        // than of the whole table, so somebody out of reach reads as not working here —
        // the same answer the narrowed reads give, because confirming that an id belongs
        // to a real colleague is itself a disclosure.
        Employee? employee = await reach.Of(viewer)
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return WorkScheduleOutcome.EmployeeNotFound;
        }

        // Null puts them back on the company default, which is a real choice and not
        // an omission — it is how somebody comes off a night shift.
        if (scheduleId is Guid id)
        {
            if (!await dbContext.WorkSchedules.AnyAsync(
                    schedule => schedule.Id == id && schedule.IsActive, cancellationToken))
            {
                return WorkScheduleOutcome.NotFound;
            }

            // Their own hours, assigned to them, is what SaveOwnHoursAsync does and is
            // allowed. Somebody else's own hours is not a pattern: two people held to
            // one personal pattern is the thing the owner column exists to prevent.
            if (await dbContext.WorkSchedules.AnyAsync(
                    schedule => schedule.Id == id
                        && schedule.OwnerEmployeeId != null
                        && schedule.OwnerEmployeeId != employeeId,
                    cancellationToken))
            {
                return WorkScheduleOutcome.PersonalSchedule;
            }
        }

        // The personal pattern they are leaving behind goes with them: a pattern
        // belonging to somebody no longer on it is a row nothing will ever read again,
        // and leaving it would make the one-per-person index refuse their next set of
        // hours. Kept when they are being put back on their own, which is a no-op.
        WorkSchedule? abandoned = await dbContext.WorkSchedules
            .FirstOrDefaultAsync(
                schedule => schedule.OwnerEmployeeId == employeeId
                    && schedule.Id != scheduleId,
                cancellationToken);

        employee.WorkScheduleId = scheduleId;
        employee.UpdatedAt = timeProvider.GetUtcNow();

        if (abandoned is not null)
        {
            dbContext.WorkSchedules.Remove(abandoned);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return WorkScheduleOutcome.Succeeded;
    }

    public async Task<WorkScheduleResult> SaveOwnHoursAsync(
        Guid employeeId,
        OwnHoursRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await reach.Of(viewer)
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return WorkScheduleResult.Failed(WorkScheduleOutcome.EmployeeNotFound);
        }

        if (await StageOwnHoursAsync(
                employee, request, timeProvider.GetUtcNow(), cancellationToken)
            is WorkScheduleOutcome problem and not WorkScheduleOutcome.Succeeded)
        {
            return WorkScheduleResult.Failed(problem);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return WorkScheduleResult.Ok(
            (await GetAsync(employee.WorkScheduleId!.Value, cancellationToken))!);
    }

    // The same work without the save, so an approval that grants somebody's request for
    // new hours writes the hours and the decision as one thing. Two saves would leave a
    // window where the hours had changed and nothing recorded why.
    //
    // The caller has already decided this employee may be touched: this does no reach
    // check of its own.
    internal async Task<WorkScheduleOutcome> StageOwnHoursAsync(
        Employee employee,
        OwnHoursRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The same rules a shared pattern is held to. A personal pattern that could skip
        // them would be a way to record hours nothing can judge a punch against.
        WorkScheduleRequest shaped = new()
        {
            Name = Named(employee),
            Days = request.Days,
            BreakMinutes = request.BreakMinutes,
            GraceMinutes = request.GraceMinutes,
        };

        if (Validate(shaped) is WorkScheduleOutcome problem)
        {
            return problem;
        }

        WorkSchedule? own = await dbContext.WorkSchedules
            .FirstOrDefaultAsync(
                schedule => schedule.OwnerEmployeeId == employee.Id, cancellationToken);

        if (own is null)
        {
            own = new WorkSchedule
            {
                Id = Guid.NewGuid(),
                OwnerEmployeeId = employee.Id,
                Name = shaped.Name,
                Days = Days(shaped),
                BreakMinutes = request.BreakMinutes,
                GraceMinutes = request.GraceMinutes,
                IsDefault = false,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            };

            dbContext.WorkSchedules.Add(own);
        }
        else
        {
            // Renamed too, so somebody who married between one edit and the next is not
            // left with their old name on their own hours.
            own.Name = shaped.Name;
            own.Days = Days(shaped);
            own.BreakMinutes = request.BreakMinutes;
            own.GraceMinutes = request.GraceMinutes;

            // Hours the company had retired come back into force by being saved again.
            own.IsActive = true;
            own.UpdatedAt = now;
        }

        // Put on them in the same write. Saving hours somebody is not held to would be a
        // screen that says it saved and an attendance record that disagrees.
        employee.WorkScheduleId = own.Id;
        employee.UpdatedAt = now;

        return WorkScheduleOutcome.Succeeded;
    }

    // Moving onto one of the company's patterns, without the save, for the same reason.
    internal async Task<WorkScheduleOutcome> StageSharedPatternAsync(
        Employee employee,
        Guid? scheduleId,
        CancellationToken cancellationToken)
    {
        if (scheduleId is Guid id
            && !await dbContext.WorkSchedules.AnyAsync(
                schedule => schedule.Id == id
                    && schedule.IsActive
                    && schedule.OwnerEmployeeId == null,
                cancellationToken))
        {
            return WorkScheduleOutcome.NotFound;
        }

        WorkSchedule? abandoned = await dbContext.WorkSchedules
            .FirstOrDefaultAsync(
                schedule => schedule.OwnerEmployeeId == employee.Id, cancellationToken);

        employee.WorkScheduleId = scheduleId;
        employee.UpdatedAt = timeProvider.GetUtcNow();

        if (abandoned is not null)
        {
            dbContext.WorkSchedules.Remove(abandoned);
        }

        return WorkScheduleOutcome.Succeeded;
    }

    public async Task<WorkScheduleDto?> OwnHoursAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // Out of reach reads as nothing, like every other narrowed read: somebody's
        // hours say where they are on a Tuesday afternoon.
        if (!await reach.Of(viewer)
            .AnyAsync(candidate => candidate.Id == employeeId, cancellationToken))
        {
            return null;
        }

        WorkSchedule? own = await dbContext.WorkSchedules
            .AsNoTracking()
            .FirstOrDefaultAsync(
                schedule => schedule.OwnerEmployeeId == employeeId, cancellationToken);

        return own is null ? null : Describe(own, assignedCount: 1);
    }

    public async Task<WorkScheduleOutcome> ClearOwnHoursAsync(
        Guid employeeId,
        Guid? scheduleId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await reach.Of(viewer)
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return WorkScheduleOutcome.EmployeeNotFound;
        }

        // The pattern they are being moved onto is checked before anything is taken
        // away: a named pattern that does not exist must not leave them with no hours.
        if (await StageSharedPatternAsync(employee, scheduleId, cancellationToken)
            is WorkScheduleOutcome problem and not WorkScheduleOutcome.Succeeded)
        {
            return problem;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return WorkScheduleOutcome.Succeeded;
    }

    // "Ada Okafor's hours". Derived rather than asked for: a personal pattern is not a
    // choice somebody names, and the name is only ever read beside the person.
    private static string Named(Employee employee)
    {
        string full = $"{employee.FirstName} {employee.LastName}".Trim();
        string suffix = full.EndsWith('s') ? "'" : "'s";

        return Shorten($"{full}{suffix} hours");
    }

    // The column is 100 characters and a name can be longer.
    private static string Shorten(string name) =>
        name.Length <= 100 ? name : name[..100];

    private static Dictionary<DayOfWeek, WorkingHours> Days(WorkScheduleRequest request) =>
        request.Days.ToDictionary(
            day => Enum.Parse<DayOfWeek>(day.Key, ignoreCase: true),
            day => new WorkingHours(day.Value.Start, day.Value.End));

    private static WorkScheduleOutcome? Validate(WorkScheduleRequest request)
    {
        if (request.Days.Count == 0)
        {
            return WorkScheduleOutcome.NoWorkingDays;
        }

        foreach (KeyValuePair<string, WorkingHoursDto> day in request.Days)
        {
            if (!Enum.TryParse(day.Key, ignoreCase: true, out DayOfWeek _))
            {
                return WorkScheduleOutcome.InvalidHours;
            }

            // Equal is refused; later-than is a night shift and wraps. A day that
            // starts and ends at the same moment is nobody's contract.
            if (day.Value.Start == day.Value.End)
            {
                return WorkScheduleOutcome.InvalidHours;
            }

            if (WorkSchedules.PaidHours(
                    new WorkingHours(day.Value.Start, day.Value.End),
                    request.BreakMinutes) <= 0m)
            {
                return WorkScheduleOutcome.BreakLongerThanShift;
            }
        }

        return request.GraceMinutes < 0 ? WorkScheduleOutcome.InvalidHours : null;
    }

    // Mapped after materialising, not projected in SQL. Days is jsonb behind a value
    // converter and WeeklyHours is a C# method, so neither survives translation — the
    // projection compiled and would have thrown on the first call.
    //
    // Cheap to do in memory: a company has a handful of schedules, not a page of them.
    private async Task<IReadOnlyList<WorkScheduleDto>> WithCountsAsync(
        List<WorkSchedule> schedules,
        CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. schedules.Select(schedule => schedule.Id)];

        // One grouped query rather than a count per row.
        Dictionary<Guid, int> counts = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.WorkScheduleId != null
                && ids.Contains(employee.WorkScheduleId.Value))
            .GroupBy(employee => employee.WorkScheduleId!.Value)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Key, row => row.Count, cancellationToken);

        return
        [
            .. schedules.Select(schedule =>
                Describe(schedule, counts.GetValueOrDefault(schedule.Id))),
        ];
    }

    private static WorkScheduleDto Describe(WorkSchedule schedule, int assignedCount) => new()
    {
        Id = schedule.Id,
        Name = schedule.Name,
        Days = schedule.Days.ToDictionary(
            day => day.Key.ToString().ToLowerInvariant(),
            day => new WorkingHoursDto { Start = day.Value.Start, End = day.Value.End },
            StringComparer.Ordinal),
        BreakMinutes = schedule.BreakMinutes,
        GraceMinutes = schedule.GraceMinutes,
        IsDefault = schedule.IsDefault,
        IsActive = schedule.IsActive,
        OwnerEmployeeId = schedule.OwnerEmployeeId,
        WeeklyHours = WorkSchedules.WeeklyHours(schedule),

        // Those explicitly on it. People on the default sit here as zero, because they
        // have made no choice — the count answers "who would I have to move before
        // deleting this", which is exactly that set.
        AssignedCount = assignedCount,
    };
}
