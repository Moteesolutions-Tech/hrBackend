using Microsoft.EntityFrameworkCore;
using Motee.Domain.Leave;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Reports;

// One absence, charged to the months it actually falls in.
//
// The frontend asked which month a request spanning two should count towards, and
// suggested splitting it by the days falling in each. That is right, and it is also the
// only answer that does not distort a chart: a fortnight from 30 March to 10 April put
// whole into March makes April look like a quiet month and March like a crisis.
//
// Why this is not a line of SQL. A leave request stores its start, its end and the days
// it cost — not which days they were. Recovering them means knowing the employee's
// working week, the company's closure days and whether the leave type is charged through
// them, and none of that can be asked of date_part over a range.
//
// Why the stored total still wins. TotalDays is snapshotted at submission, deliberately,
// so that a public holiday declared afterwards does not silently reduce leave somebody
// already took. Recomputing the split today can therefore disagree with what was charged
// — by a day, in a company that has since changed its working week. When it does, the
// difference goes to the first month rather than being left to float: the stored figure
// is the one somebody's balance was docked, and a breakdown that does not add up to it
// is the breakdown that is wrong.
// Not built on HolidayLookup, deliberately. That class answers one date range for one
// department, which is right for costing a booking and wrong here: a year's register
// touches every department, and asking it per department is a query per group. The rows
// are read once over the whole window instead and Closes is asked of each in memory —
// the same domain rule, from the same table, on the same date filter.
internal sealed class LeaveMonthSplit(MoteeDbContext dbContext)
{
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<MonthDays>>> OfAsync(
        IReadOnlyList<LeaveSpan> spans,
        CancellationToken cancellationToken = default)
    {
        Dictionary<Guid, IReadOnlyList<MonthDays>> split = [];

        // The common case, and worth keeping out of everything below: a request inside
        // one month needs no calendar at all, because every day it cost fell in that
        // month by definition.
        List<LeaveSpan> straddling = [];

        foreach (LeaveSpan span in spans)
        {
            if (FirstOfMonth(span.Start) == FirstOfMonth(span.End))
            {
                split[span.Id] = [new MonthDays(FirstOfMonth(span.Start), span.Days)];

                continue;
            }

            straddling.Add(span);
        }

        if (straddling.Count == 0)
        {
            return split;
        }

        Calendar calendar = await CalendarAsync(straddling, cancellationToken);

        foreach (LeaveSpan span in straddling)
        {
            split[span.Id] = Apportion(span, calendar);
        }

        return split;
    }

    // Everything the straddling requests between them need, read in three queries rather
    // than three per request. A year's leave for a large company is a few hundred
    // requests that cross a month boundary, and asking per request is how a report that
    // worked in testing takes a minute in a real company.
    private async Task<Calendar> CalendarAsync(
        IReadOnlyList<LeaveSpan> spans,
        CancellationToken cancellationToken)
    {
        DateOnly from = spans.Min(span => span.Start);
        DateOnly to = spans.Max(span => span.End);

        // Every closure in the window once, then asked per department in memory. The
        // exemption list is jsonb and cannot be filtered in SQL, and after the date range
        // narrows there are a couple of dozen rows to test.
        List<PublicHoliday> closures = await dbContext.PublicHolidays
            .AsNoTracking()
            .Where(holiday => holiday.Date >= from && holiday.Date <= to)
            .ToListAsync(cancellationToken);

        Guid[] employeeIds = [.. spans.Select(span => span.EmployeeId).Distinct()];

        List<(Guid EmployeeId, Guid ScheduleId)> scheduled =
        [
            .. (await dbContext.Employees
                .AsNoTracking()
                .Where(employee => employeeIds.Contains(employee.Id)
                    && employee.WorkScheduleId != null)
                .Select(employee => new
                {
                    employee.Id,
                    ScheduleId = employee.WorkScheduleId!.Value,
                })
                .ToListAsync(cancellationToken))
                .Select(row => (row.Id, row.ScheduleId)),
        ];

        Guid[] scheduleIds = [.. scheduled.Select(row => row.ScheduleId).Distinct()];

        Dictionary<Guid, HashSet<DayOfWeek>> patterns =
            (await dbContext.WorkSchedules
                .AsNoTracking()
                .Where(schedule => scheduleIds.Contains(schedule.Id))
                .ToListAsync(cancellationToken))
            .ToDictionary(schedule => schedule.Id, schedule => schedule.Days.Keys.ToHashSet());

        Guid[] leaveTypeIds = [.. spans.Select(span => span.LeaveTypeId).Distinct()];

        Dictionary<Guid, bool> throughHolidays = await dbContext.LeavePolicies
            .AsNoTracking()
            .Where(policy => leaveTypeIds.Contains(policy.LeaveTypeId) && policy.IsActive)
            .GroupBy(policy => policy.LeaveTypeId)
            .ToDictionaryAsync(
                group => group.Key,
                group => group.Min(policy => policy.ExcludePublicHolidays),
                cancellationToken);

        return new Calendar
        {
            Closures = closures,
            Patterns = scheduled
                .Where(row => patterns.ContainsKey(row.ScheduleId))
                .ToDictionary(row => row.EmployeeId, row => patterns[row.ScheduleId]),
            ExcludesHolidays = throughHolidays,
        };
    }

    private static IReadOnlyList<MonthDays> Apportion(LeaveSpan span, Calendar calendar)
    {
        IReadOnlySet<DateOnly> closures = calendar.ClosuresFor(span.DepartmentId);
        IReadOnlySet<DayOfWeek>? pattern = calendar.Patterns.GetValueOrDefault(span.EmployeeId);

        // True unless a policy says otherwise, matching the column's own default: a
        // leave type with no active policy is charged the way the great majority are.
        bool excludeHolidays = calendar.ExcludesHolidays.GetValueOrDefault(span.LeaveTypeId, true);

        List<MonthDays> parts = [];

        for (DateOnly month = FirstOfMonth(span.Start);
            month <= FirstOfMonth(span.End);
            month = month.AddMonths(1))
        {
            DateOnly from = month < span.Start ? span.Start : month;
            DateOnly to = LastOfMonth(month) > span.End ? span.End : LastOfMonth(month);

            parts.Add(new MonthDays(
                month,
                WorkingDays.Between(from, to, closures, excludeHolidays, pattern)));
        }

        decimal counted = parts.Sum(part => part.Days);

        // Nothing recoverable — a working week that has since changed to exclude every
        // day this person was away, or a closure list that has swallowed the lot. Fall
        // back to calendar days, which at least puts the absence in roughly the right
        // months rather than all of it in the first.
        if (counted <= 0m)
        {
            return ByCalendarDays(span);
        }

        if (counted == span.Days)
        {
            return parts;
        }

        // The stored total wins. See the note above the class.
        parts[0] = parts[0] with { Days = parts[0].Days + (span.Days - counted) };

        return parts;
    }

    private static IReadOnlyList<MonthDays> ByCalendarDays(LeaveSpan span)
    {
        List<MonthDays> parts = [];
        int total = span.End.DayNumber - span.Start.DayNumber + 1;

        for (DateOnly month = FirstOfMonth(span.Start);
            month <= FirstOfMonth(span.End);
            month = month.AddMonths(1))
        {
            DateOnly from = month < span.Start ? span.Start : month;
            DateOnly to = LastOfMonth(month) > span.End ? span.End : LastOfMonth(month);

            parts.Add(new MonthDays(
                month,
                Math.Round(span.Days * (to.DayNumber - from.DayNumber + 1) / total, 2)));
        }

        // Rounding has to land somewhere, and it lands on the first month for the same
        // reason the difference does.
        decimal counted = parts.Sum(part => part.Days);

        parts[0] = parts[0] with { Days = parts[0].Days + (span.Days - counted) };

        return parts;
    }

    private static DateOnly FirstOfMonth(DateOnly day) => new(day.Year, day.Month, 1);

    private static DateOnly LastOfMonth(DateOnly day) =>
        new(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month));

    private sealed record Calendar
    {
        public required IReadOnlyList<PublicHoliday> Closures { get; init; }

        public required IReadOnlyDictionary<Guid, HashSet<DayOfWeek>> Patterns { get; init; }

        public required IReadOnlyDictionary<Guid, bool> ExcludesHolidays { get; init; }

        // Cached per department: a company's whole leave register usually touches a
        // handful of departments, and Closes walks an exemption list each time.
        private Dictionary<Guid, HashSet<DateOnly>> Resolved { get; } = [];

        public IReadOnlySet<DateOnly> ClosuresFor(Guid? departmentId)
        {
            Guid key = departmentId ?? Guid.Empty;

            if (Resolved.TryGetValue(key, out HashSet<DateOnly>? cached))
            {
                return cached;
            }

            HashSet<DateOnly> dates =
            [
                .. Closures
                    .Where(closure => closure.Closes(departmentId))
                    .Select(closure => closure.Date),
            ];

            Resolved[key] = dates;

            return dates;
        }
    }
}

// One approved absence, reduced to what apportioning it needs.
internal sealed record LeaveSpan
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    // Theirs, for the closure days that exempt a department.
    public required Guid? DepartmentId { get; init; }

    // Which leave type, for whether it is charged through public holidays.
    public required Guid LeaveTypeId { get; init; }

    public required DateOnly Start { get; init; }

    public required DateOnly End { get; init; }

    // What it was charged at submission. The figure the split has to add up to.
    public required decimal Days { get; init; }
}

internal readonly record struct MonthDays(DateOnly Month, decimal Days);
