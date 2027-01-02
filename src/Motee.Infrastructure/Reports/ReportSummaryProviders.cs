using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Reports;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Reports;

// The figures a report's rows add up to, per department and for the company.
//
// Why these are queried here rather than read off the rows the report returns. A
// summary covers the whole result, not a page of it, and the report's own reads are
// paged — totalling a page would produce a figure that changes when somebody clicks
// "next". The alternative, reading every row unpaged and adding them up in memory, is
// the thing the catalogue's own note warns about: it works until the table is big.
//
// So each dataset gets a narrow projection of exactly the fields its figures need,
// narrowed in SQL by the same scope and the same filters the rows are, and grouped in
// memory afterwards. The projection is the part that makes this safe — a headcount
// reads six columns per person, not the roster.
//
// Grouping happens in memory rather than in SQL on purpose. Two of these figures cannot
// be expressed as a GROUP BY at all: the month a leave request falls in needs the
// working calendar (see LeaveMonthSplit), and the departments with nobody in them have
// to appear at zero, which is a left join against a list this class already has.
internal sealed class ReportSummaryProviders(
    MoteeDbContext dbContext,
    Authorization.EmployeeReach reach,
    ReportLookups lookups,
    LeaveMonthSplit months)
{
    // What the people with no department are called. Not "Unassigned": a company that
    // has not filled in departments yet would read its whole headcount as a problem.
    private const string NoDepartment = "No department";

    private const string Everyone = "All departments";

    public async Task<ReportSummaryDto?> SummaryAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        DateOnly asOf,
        CancellationToken cancellationToken) =>
        dataset.Key switch
        {
            "employees" => await HeadcountAsync(
                dataset, scope, viewerEmployeeId, filters, asOf, cancellationToken),
            "leave" => await LeaveAsync(
                dataset, scope, viewerEmployeeId, filters, asOf, cancellationToken),

            // Null rather than an exception, unlike the row providers: a dataset with no
            // figures is a legitimate request the service refuses by name, not a
            // programming error. The catalogue is asked before this is called, so this
            // arm is reached only if a dataset declares figures and nothing here totals
            // them — which the summary tests catch.
            _ => null,
        };

    // ── headcount by department ─────────────────────────────────────────────

    private async Task<ReportSummaryDto?> HeadcountAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        Viewer viewer = Viewer.Of(scope, viewerEmployeeId);

        Guid? departmentId = await lookups.DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        // A filter naming a department that does not exist narrows to nobody rather than
        // to everybody, matching the rows exactly.
        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Nothing(dataset, asOf);
        }

        if (!TryParse(Filter(filters, "status"), out EmployeeStatus? status)
            || !TryParse(Filter(filters, "employmentType"), out EmploymentType? employmentType)
            || !TryParse(Filter(filters, "workMode"), out WorkMode? workMode))
        {
            return Nothing(dataset, asOf);
        }

        DateOnly? startedOn = null;

        if (Filter(filters, "startDate") is string startFilter)
        {
            startedOn = ReportFilterReading.Day(startFilter);

            if (startedOn is null)
            {
                return Nothing(dataset, asOf);
            }
        }

        IQueryable<Employee> people = dbContext.Employees.AsNoTracking();

        // The reach filter first, before the caller's own, which is the house order: a
        // narrowing that runs after the filters is one somebody can forget to apply.
        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.IdsOf(viewer);
            people = people.Where(employee => reachable.Contains(employee.Id));
        }

        // Matching the employee register's own default: deleted rows live behind their
        // own tab and stay out of headcount.
        people = status is EmployeeStatus wanted
            ? people.Where(employee => employee.Status == wanted)
            : people.Where(employee => employee.Status != EmployeeStatus.Deleted);

        if (departmentId is Guid department)
        {
            people = people.Where(employee => employee.DepartmentId == department);
        }

        if (employmentType is EmploymentType type)
        {
            people = people.Where(employee => employee.EmploymentType == type);
        }

        if (workMode is WorkMode mode)
        {
            people = people.Where(employee => employee.WorkMode == mode);
        }

        // Somebody with no start date recorded is outside any range rather than silently
        // inside every one, which is how the register reads it.
        if (startedOn is DateOnly joined)
        {
            people = people.Where(employee =>
                employee.StartDate != null && employee.StartDate == joined);
        }

        // Grade and gender are narrowed here in SQL; the rows narrow on them in memory
        // after an unpaged read, because the employee service has no filter for either.
        // Different mechanisms, the same rule: exact and case-insensitive, and a person
        // with nothing recorded in the column does not match a filter asking for
        // something.
        if (Filter(filters, "grade") is string grade)
        {
            people = people.Where(employee => employee.Grade != null
                && EF.Functions.ILike(employee.Grade, ReportFilterReading.Escaped(grade), "\\"));
        }

        if (Filter(filters, "gender") is string gender)
        {
            people = people.Where(employee => employee.Gender != null
                && EF.Functions.ILike(employee.Gender, ReportFilterReading.Escaped(gender), "\\"));
        }

        // Its own exact match, beside grade and gender and by the same rule: the whole
        // title, ignoring capitals. It used to be folded into the search below, which
        // matches first name, last name, email and department and not job title — so the
        // filter narrowed nothing and the figures counted the whole roster.
        //
        // The rows apply the identical rule, in ReportRowProviders. They have to: a total
        // that narrowed differently from the table under it is the failure these figures
        // exist to prevent.
        if (Filter(filters, "jobTitle") is string jobTitle)
        {
            people = people.Where(employee => employee.JobTitle != null
                && EF.Functions.ILike(
                    employee.JobTitle, ReportFilterReading.Escaped(jobTitle), "\\"));
        }

        // The same search the roster report runs, on the same single box: first name,
        // last name, email and department.
        if (Filter(filters, "fullName") is string search)
        {
            string pattern = $"%{ReportFilterReading.Escaped(search)}%";

            people = people.Where(employee =>
                EF.Functions.ILike(employee.FirstName, pattern, "\\")
                || EF.Functions.ILike(employee.LastName, pattern, "\\")
                || EF.Functions.ILike(employee.Email, pattern, "\\")
                || dbContext.Departments.Any(department =>
                    department.Id == employee.DepartmentId
                    && EF.Functions.ILike(department.Name, pattern, "\\")));
        }

        // Six fields per person. The grade, gender, pay and contact details the roster
        // report reads are not here because no figure needs them, and reading them for a
        // total would widen who sees them to anybody who can count staff.
        List<HeadcountFact> facts =
        [
            .. await people
                .Select(employee => new HeadcountFact
                {
                    DepartmentId = employee.DepartmentId,
                    Status = employee.Status,
                    EmploymentType = employee.EmploymentType,
                    StartDate = employee.StartDate,

                    // Asked of the register rather than counted from the rows in hand: a
                    // manager whose reports are all in another department still manages
                    // somebody, and a department-scoped viewer cannot see them to count.
                    Manages = dbContext.Employees.Any(other =>
                        other.ManagerId == employee.Id
                        && other.Status != EmployeeStatus.Deleted),
                })
                .ToListAsync(cancellationToken),
        ];

        IReadOnlyList<MonthKey> window = LastTwelveMonths(asOf);

        IReadOnlyList<DepartmentName> departments = await DepartmentsAsync(
            viewer, departmentId, cancellationToken);

        return new ReportSummaryDto
        {
            Dataset = dataset.Key,
            Label = dataset.Label,
            Measures = dataset.Measures,
            Series = dataset.Series,
            Groups =
            [
                .. Grouped(
                    facts,
                    fact => fact.DepartmentId,
                    departments,
                    (name, id, group) => Headcount(name, id, group, window, asOf)),
            ],
            Total = Headcount(Everyone, null, facts, window, asOf),
            AsOf = asOf,
        };
    }

    private static ReportSummaryGroupDto Headcount(
        string name,
        Guid? departmentId,
        IReadOnlyList<HeadcountFact> facts,
        IReadOnlyList<MonthKey> window,
        DateOnly asOf)
    {
        List<HeadcountFact> inPost =
        [
            .. facts.Where(fact => EmployeeLifecycle.InPost.Contains(fact.Status)),
        ];

        // Over the people with a date on file, not over everybody. Counting somebody
        // whose start date was never recorded as nought years would report a figure
        // about data entry rather than about length of service.
        decimal[] tenures =
        [
            .. inPost
                .Where(fact => fact.StartDate is not null)
                .Select(fact => Years(fact.StartDate!.Value, asOf)),
        ];

        return new ReportSummaryGroupDto
        {
            DepartmentId = departmentId,
            Name = name,
            Measures = new Dictionary<string, decimal>(StringComparer.Ordinal)
            {
                ["inPost"] = inPost.Count,
                ["leaving"] = facts.Count(
                    fact => fact.Status == EmployeeStatus.Offboarding),
                ["managers"] = inPost.Count(fact => fact.Manages),
                ["averageTenureYears"] = tenures.Length == 0
                    ? 0m
                    : Math.Round(tenures.Average(), 1, MidpointRounding.AwayFromZero),
            },
            Series = new Dictionary<string, IReadOnlyList<ReportSeriesPointDto>>(
                StringComparer.Ordinal)
            {
                ["byEmploymentType"] =
                [
                    .. inPost
                        .GroupBy(fact => fact.EmploymentType)
                        .Select(group => new ReportSeriesPointDto
                        {
                            Key = group.Key?.ToString() ?? "Unrecorded",
                            Label = group.Key is EmploymentType type
                                ? Spaced(type.ToString())
                                : "Not recorded",
                            Value = group.Count(),
                        })
                        .OrderByDescending(point => point.Value)
                        .ThenBy(point => point.Key, StringComparer.Ordinal),
                ],

                // The whole window whatever the hiring, so a chart of a quiet year is a
                // flat line rather than three bars and a gap the client has to invent
                // the months for.
                ["joinedByMonth"] =
                [
                    .. window.Select(month => new ReportSeriesPointDto
                    {
                        Key = month.Key,
                        Label = month.Label,
                        Value = facts.Count(fact =>
                            fact.StartDate is DateOnly started
                            && started.Year == month.Month.Year
                            && started.Month == month.Month.Month),
                    }),
                ],
            },
        };
    }

    // ── leave by department ─────────────────────────────────────────────────

    private async Task<ReportSummaryDto?> LeaveAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        Viewer viewer = Viewer.Of(scope, viewerEmployeeId);

        Guid? departmentId = await lookups.DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Nothing(dataset, asOf);
        }

        Guid? leaveTypeId = await lookups.LeaveTypeIdAsync(
            Filter(filters, "type"), cancellationToken);

        if (Filter(filters, "type") is not null && leaveTypeId is null)
        {
            return Nothing(dataset, asOf);
        }

        if (!TryParse(Filter(filters, "status"), out LeaveRequestStatus? status))
        {
            return Nothing(dataset, asOf);
        }

        DateOnly? from = null;

        if (Filter(filters, "startDate") is string fromFilter)
        {
            from = ReportFilterReading.Day(fromFilter);

            if (from is null)
            {
                return Nothing(dataset, asOf);
            }
        }

        DateOnly? to = null;

        if (Filter(filters, "endDate") is string toFilter)
        {
            to = ReportFilterReading.Day(toFilter);

            if (to is null)
            {
                return Nothing(dataset, asOf);
            }
        }

        List<LeaveFact> facts = await LeaveFactsAsync(
            viewer, departmentId, leaveTypeId, status, from, to, cancellationToken);

        // The one figure that does not follow the report's date filter. "On leave today"
        // is a question about right now, and answering it inside a filter for last March
        // would report nobody away and read as a quiet week. Everything else a filter
        // says still applies to it, so this is the same read with the date dropped — and
        // no read at all when there was no date filter to drop.
        List<LeaveFact> away =
        [
            .. (from is null && to is null
                ? facts
                : await LeaveFactsAsync(
                    viewer, departmentId, leaveTypeId, status, null, null, cancellationToken))
                .Where(fact => Covers(fact, asOf)),
        ];

        IReadOnlyDictionary<Guid, IReadOnlyList<MonthDays>> split = await months.OfAsync(
            [
                .. facts
                    .Where(fact => fact.Status == LeaveRequestStatus.Approved)
                    .Select(fact => new LeaveSpan
                    {
                        Id = fact.Id,
                        EmployeeId = fact.EmployeeId,
                        DepartmentId = fact.DepartmentId,
                        LeaveTypeId = fact.LeaveTypeId,
                        Start = fact.StartDate,
                        End = fact.EndDate,
                        Days = fact.TotalDays,
                    }),
            ],
            cancellationToken);

        IReadOnlyList<MonthKey> window = Spanning(facts, split);

        IReadOnlyList<DepartmentName> departments = await DepartmentsAsync(
            viewer, departmentId, cancellationToken);

        return new ReportSummaryDto
        {
            Dataset = dataset.Key,
            Label = dataset.Label,
            Measures = dataset.Measures,
            Series = dataset.Series,
            Groups =
            [
                .. Grouped(
                    facts,
                    fact => fact.DepartmentId,
                    departments,
                    (name, id, group) => Leave(
                        name,
                        id,
                        group,
                        [.. away.Where(fact => fact.DepartmentId == id)],
                        split,
                        window)),
            ],
            Total = Leave(Everyone, null, facts, away, split, window),
            AsOf = asOf,
        };
    }

    private async Task<List<LeaveFact>> LeaveFactsAsync(
        Viewer viewer,
        Guid? departmentId,
        Guid? leaveTypeId,
        LeaveRequestStatus? status,
        DateOnly? from,
        DateOnly? to,
        CancellationToken cancellationToken)
    {
        IQueryable<LeaveRequest> requests = dbContext.LeaveRequests.AsNoTracking();

        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.IdsOf(viewer);
            requests = requests.Where(request => reachable.Contains(request.EmployeeId));
        }

        if (leaveTypeId is Guid type)
        {
            requests = requests.Where(request => request.LeaveTypeId == type);
        }

        if (status is LeaveRequestStatus wanted)
        {
            requests = requests.Where(request => request.Status == wanted);
        }

        // Overlap, not start date, matching the leave register exactly: a fortnight
        // beginning last Friday is still absence during this week, and a total that
        // dropped it would show the office fully staffed when it is not. Narrowing on
        // StartDate here instead looked right and disagreed with the rows.
        if (from is DateOnly start)
        {
            requests = requests.Where(request => request.EndDate >= start);
        }

        // The other end of the same overlap, and the same rule the register uses: a
        // request that starts after the window is outside it, whatever it does later.
        // Together the pair is "absence during these dates", which is what a year of
        // leave means.
        if (to is DateOnly end)
        {
            requests = requests.Where(request => request.StartDate <= end);
        }

        // Joined to the employee for the department, because a leave request does not
        // carry one — and the department a person is in now is the one the breakdown is
        // about.
        var rows = await requests
            .Join(
                dbContext.Employees.AsNoTracking(),
                request => request.EmployeeId,
                employee => employee.Id,
                (request, employee) => new
                {
                    request.Id,
                    request.EmployeeId,
                    EmployeeName = employee.FirstName + " " + employee.LastName,
                    employee.DepartmentId,
                    request.LeaveTypeId,
                    request.StartDate,
                    request.EndDate,
                    request.TotalDays,
                    request.Status,
                })
            .Where(row => departmentId == null || row.DepartmentId == departmentId)
            .ToListAsync(cancellationToken);

        Guid[] typeIds = [.. rows.Select(row => row.LeaveTypeId).Distinct()];

        Dictionary<Guid, string> typeNames = await dbContext.LeaveTypes
            .AsNoTracking()
            .Where(candidate => typeIds.Contains(candidate.Id))
            .ToDictionaryAsync(
                candidate => candidate.Id, candidate => candidate.Name, cancellationToken);

        return
        [
            .. rows.Select(row => new LeaveFact
            {
                Id = row.Id,
                EmployeeId = row.EmployeeId,
                EmployeeName = row.EmployeeName,
                DepartmentId = row.DepartmentId,
                LeaveTypeId = row.LeaveTypeId,
                LeaveTypeName = typeNames.GetValueOrDefault(row.LeaveTypeId, "Leave"),
                StartDate = row.StartDate,
                EndDate = row.EndDate,
                TotalDays = row.TotalDays,
                Status = row.Status,
            }),
        ];
    }

    private static ReportSummaryGroupDto Leave(
        string name,
        Guid? departmentId,
        IReadOnlyList<LeaveFact> facts,
        IReadOnlyList<LeaveFact> away,
        IReadOnlyDictionary<Guid, IReadOnlyList<MonthDays>> split,
        IReadOnlyList<MonthKey> window)
    {
        // Rejected and cancelled count towards none of these. A refused request is not
        // leave anybody took, and counting it would make a department that asks a lot
        // and is turned down look like one that is never at its desk.
        List<LeaveFact> approved =
        [
            .. facts.Where(fact => fact.Status == LeaveRequestStatus.Approved),
        ];

        decimal days = approved.Sum(fact => fact.TotalDays);
        int people = approved.Select(fact => fact.EmployeeId).Distinct().Count();

        Dictionary<string, decimal> byMonth = new(StringComparer.Ordinal);

        foreach (LeaveFact fact in approved)
        {
            foreach (MonthDays part in split.GetValueOrDefault(fact.Id, []))
            {
                string key = Key(part.Month);

                byMonth[key] = byMonth.GetValueOrDefault(key) + part.Days;
            }
        }

        return new ReportSummaryGroupDto
        {
            DepartmentId = departmentId,
            Name = name,
            Measures = new Dictionary<string, decimal>(StringComparer.Ordinal)
            {
                ["approvedDays"] = days,
                ["people"] = people,

                // Worked out here rather than by averaging the departments, because an
                // average of averages is not an average: a two-person department and a
                // two-hundred-person one do not weigh the same.
                ["averageDaysPerPerson"] = people == 0
                    ? 0m
                    : Math.Round(days / people, 1, MidpointRounding.AwayFromZero),
                ["pendingRequests"] = facts.Count(
                    fact => fact.Status == LeaveRequestStatus.Pending),
                ["onLeaveToday"] = away
                    .Where(fact => fact.Status == LeaveRequestStatus.Approved)
                    .Select(fact => fact.EmployeeId)
                    .Distinct()
                    .Count(),
            },
            Series = new Dictionary<string, IReadOnlyList<ReportSeriesPointDto>>(
                StringComparer.Ordinal)
            {
                ["daysByType"] =
                [
                    .. approved
                        .GroupBy(fact => fact.LeaveTypeName)
                        .Select(group => new ReportSeriesPointDto
                        {
                            Key = group.Key,
                            Label = group.Key,
                            Value = group.Sum(fact => fact.TotalDays),
                        })
                        .OrderByDescending(point => point.Value)
                        .ThenBy(point => point.Key, StringComparer.Ordinal),
                ],

                // Every month between the first and the last, so a chart has a
                // continuous axis rather than March beside June.
                ["daysByMonth"] =
                [
                    .. window.Select(month => new ReportSeriesPointDto
                    {
                        Key = month.Key,
                        Label = month.Label,
                        Value = byMonth.GetValueOrDefault(month.Key),
                    }),
                ],

                // Who took it, ranked. Only the people who took some: a department's
                // whole roster at zero is the employee register, and this is a
                // breakdown of the days in the measure above it — which is why these
                // sum to approvedDays and a roster would not.
                ["daysByPerson"] =
                [
                    .. approved
                        .GroupBy(fact => fact.EmployeeId)
                        .Select(group => new ReportSeriesPointDto
                        {
                            Key = group.Key.ToString(),
                            Label = group.First().EmployeeName,
                            Value = group.Sum(fact => fact.TotalDays),
                        })
                        .OrderByDescending(point => point.Value)
                        .ThenBy(point => point.Label, StringComparer.Ordinal),
                ],
            },
        };
    }

    // ── shared ──────────────────────────────────────────────────────────────

    // One group per department the caller reaches, plus the people in none.
    //
    // Departments with nobody in them are kept at zero rather than dropped: a department
    // that has just lost its last person is the one somebody is looking for, and a
    // missing row reads as a department that does not exist. The no-department group is
    // the other half of the same promise — without it the groups do not add up to the
    // total, and the first question anybody asks of a breakdown is why it is short.
    private static IEnumerable<ReportSummaryGroupDto> Grouped<T>(
        IReadOnlyList<T> facts,
        Func<T, Guid?> departmentOf,
        IReadOnlyList<DepartmentName> departments,
        Func<string, Guid?, IReadOnlyList<T>, ReportSummaryGroupDto> build)
    {
        foreach (DepartmentName department in departments)
        {
            yield return build(
                department.Name,
                department.Id,
                [.. facts.Where(fact => departmentOf(fact) == department.Id)]);
        }

        List<T> unassigned = [.. facts.Where(fact => departmentOf(fact) is null)];

        // Only when there is somebody in it. An empty department is worth showing
        // because somebody named it; an empty non-department is a row about nothing.
        if (unassigned.Count > 0)
        {
            yield return build(NoDepartment, null, unassigned);
        }
    }

    private async Task<IReadOnlyList<DepartmentName>> DepartmentsAsync(
        Viewer viewer,
        Guid? only,
        CancellationToken cancellationToken)
    {
        IQueryable<Domain.Organisation.Department> departments =
            dbContext.Departments.AsNoTracking();

        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.DepartmentIdsOf(viewer);
            departments = departments.Where(department => reachable.Contains(department.Id));
        }

        if (only is Guid one)
        {
            departments = departments.Where(department => department.Id == one);
        }

        return
        [
            .. (await departments
                .OrderBy(department => department.Name)
                .Select(department => new { department.Id, department.Name })
                .ToListAsync(cancellationToken))
                .Select(row => new DepartmentName { Id = row.Id, Name = row.Name }),
        ];
    }

    // An empty answer that still carries every declared figure, for a filter that
    // narrows to nobody. The alternative — refusing — would read as a broken report
    // when the honest answer is that nothing matched.
    private static ReportSummaryDto Nothing(ReportDataset dataset, DateOnly asOf) =>
        new()
        {
            Dataset = dataset.Key,
            Label = dataset.Label,
            Measures = dataset.Measures,
            Series = dataset.Series,
            Groups = [],
            Total = new ReportSummaryGroupDto
            {
                Name = Everyone,
                Measures = dataset.Measures.ToDictionary(
                    figure => figure.Key, _ => 0m, StringComparer.Ordinal),
                Series = dataset.Series.ToDictionary(
                    figure => figure.Key,
                    _ => (IReadOnlyList<ReportSeriesPointDto>)[],
                    StringComparer.Ordinal),
            },
            AsOf = asOf,
        };

    private static IReadOnlyList<MonthKey> LastTwelveMonths(DateOnly asOf)
    {
        DateOnly first = new DateOnly(asOf.Year, asOf.Month, 1).AddMonths(-11);

        return [.. Enumerable.Range(0, 12).Select(step => Month(first.AddMonths(step)))];
    }

    // Every month the approved leave touches, end to end. Empty when there is none,
    // which a chart draws as an empty chart rather than as this year.
    private static IReadOnlyList<MonthKey> Spanning(
        IReadOnlyList<LeaveFact> facts,
        IReadOnlyDictionary<Guid, IReadOnlyList<MonthDays>> split)
    {
        DateOnly[] touched =
        [
            .. facts
                .Where(fact => fact.Status == LeaveRequestStatus.Approved)
                .SelectMany(fact => split.GetValueOrDefault(fact.Id, []))
                .Select(part => part.Month),
        ];

        if (touched.Length == 0)
        {
            return [];
        }

        DateOnly first = touched.Min();
        DateOnly last = touched.Max();

        List<MonthKey> window = [];

        for (DateOnly month = first; month <= last; month = month.AddMonths(1))
        {
            window.Add(Month(month));
        }

        return window;
    }

    private static MonthKey Month(DateOnly month) =>
        new()
        {
            Month = month,
            Key = Key(month),
            Label = month.ToString("MMM yyyy", CultureInfo.InvariantCulture),
        };

    // Sortable as a string, which is what a client grouping or ordering by it needs.
    private static string Key(DateOnly month) =>
        month.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static bool Covers(LeaveFact fact, DateOnly day) =>
        fact.StartDate <= day && fact.EndDate >= day;

    private static decimal Years(DateOnly from, DateOnly to) =>
        to < from ? 0m : (decimal)(to.DayNumber - from.DayNumber) / 365.25m;

    // "FullTime" as "Full Time". The enum is the key and this is the label, so a client
    // sorting or matching on the value is unaffected by the wording.
    private static string Spaced(string name) =>
        string.Concat(name.Select((letter, index) =>
            index > 0 && char.IsUpper(letter) ? $" {letter}" : $"{letter}"));

    private static string? Filter(
        IReadOnlyDictionary<string, string?>? filters, string key) =>
        ReportFilterReading.Value(filters, key);

    private static bool TryParse<T>(string? value, out T? parsed) where T : struct, Enum =>
        ReportFilterReading.TryParse(value, out parsed);

    private sealed record HeadcountFact
    {
        public required Guid? DepartmentId { get; init; }

        public required EmployeeStatus Status { get; init; }

        // Qualified because the property and the type share a name, and inside the
        // record the name resolves to the property.
        public required Domain.Organisation.EmploymentType? EmploymentType { get; init; }

        public required DateOnly? StartDate { get; init; }

        public required bool Manages { get; init; }
    }

    private sealed record LeaveFact
    {
        public required Guid Id { get; init; }

        public required Guid EmployeeId { get; init; }

        // Read with the department, off the same join. The per-person breakdown is
        // keyed by id and labelled with this: two people share a name often enough that
        // a name is not a key.
        public required string EmployeeName { get; init; }

        public required Guid? DepartmentId { get; init; }

        public required Guid LeaveTypeId { get; init; }

        public required string LeaveTypeName { get; init; }

        public required DateOnly StartDate { get; init; }

        public required DateOnly EndDate { get; init; }

        public required decimal TotalDays { get; init; }

        public required LeaveRequestStatus Status { get; init; }
    }

    private sealed record DepartmentName
    {
        public required Guid Id { get; init; }

        public required string Name { get; init; }
    }

    private sealed record MonthKey
    {
        public required DateOnly Month { get; init; }

        public required string Key { get; init; }

        public required string Label { get; init; }
    }
}
