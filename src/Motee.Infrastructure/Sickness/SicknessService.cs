using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Audit;
using Motee.Application.Common;
using Motee.Application.Sickness;
using Motee.Application.Tenancy;
using Motee.Domain.Approvals;
using Motee.Domain.Attendance;
using Motee.Domain.Audit;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Domain.Sickness;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// Absence records, and the three things derived from them.
//
// The derivations are the reason this service is bigger than a CRUD wrapper.
// Fit-note status, the Bradford score and whether a return-to-work is overdue
// are all functions of today's date, and all three were stored on the
// frontend — which is why a three-day absence that ran to three weeks never
// appeared on the list of notes to chase.
internal sealed class SicknessService(
    MoteeDbContext dbContext,
    IApprovalService approvals,
    SicknessRuleResolver rules,
    AbsenceRules policies,
    Notifications.SchemeNotifier notifier,
    ICurrentTenant currentTenant,
    ICurrentEmployee currentEmployee,
    Authorization.EmployeeReach reach,

    // What the absence cost, which is the one figure on the summary this service has no
    // business working out itself: it needs earnings, the company's scheme steps and the
    // statutory floor. Estimating it from a day rate would give payroll one number and
    // the absence report another.
    ISickPayService sickPay,

    // Reading why somebody was off is recorded. It is the one field on this table where
    // "who has read this" is a question somebody may have to answer.
    IAuditTrail audit,
    TimeProvider timeProvider) : ISicknessService
{
    // Whose absences this caller may see, which no filter on the query can widen.
    //
    // A different job from canViewMedical, which decides what is shown of an absence.
    // Both are needed: withholding the reason does not help if the person, the dates and
    // the score are returned for the whole company.
    //
    // Applied in ListAsync, in CountingAsync (which the summary and the alerts share),
    // on every read by id, and on both Bradford reads. A board that narrows and a by-id
    // read that does not is not a control, because an id is a guess away.
    private IQueryable<SicknessRecord> Narrow(IQueryable<SicknessRecord> rows, Viewer viewer) =>
        Reachable(viewer) is IQueryable<Guid> reachable
            ? rows.Where(record => reachable.Contains(record.EmployeeId))
            : rows;

    // Null means everybody, which is not the same as nobody: a viewer who reaches nobody
    // gets an empty set here and must see nothing.
    private IQueryable<Guid>? Reachable(Viewer viewer) =>
        viewer.ReachesEveryone ? null : reach.IdsOf(viewer);

    // Four calendar weeks off in one stretch. The point at which an absence
    // stops being an illness to cover for and becomes a case to manage.
    //
    // Not a scheme setting — the client's builder does not offer one — but a company
    // setting: it now comes off the company's absence rules, with 28 as the default
    // every company had while it was compiled in here.
    private async Task<int> LongTermDaysAsync(CancellationToken cancellationToken) =>
        (await policies.ForAsync(cancellationToken)).LongTermDays;

    // A return-to-work conversation is supposed to happen on the day somebody
    // is back. Three days' grace before it is chased.
    private const int ReturnToWorkGraceDays = 3;

    private static readonly DayOfWeek[] WeekdayFallback =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
    ];

    private Dictionary<Guid, Person>? _people;

    private Dictionary<Guid, IReadOnlySet<DayOfWeek>>? _patterns;

    private HashSet<DateOnly>? _holidays;

    private string? _zone;

    // ── reading ─────────────────────────────────────────────────────────────

    public async Task<PagedResult<SicknessRecordDto>> ListAsync(
        SicknessQuery query,
        Viewer viewer,
        bool canViewMedical = false,
        bool includeReasonDetail = false,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);

        // Narrowed before any filter off the query, so a query naming somebody out of
        // reach cannot widen it — it narrows an already-narrowed set to nothing.
        IQueryable<SicknessRecord> rows = Narrow(
            dbContext.SicknessRecords.AsNoTracking(), viewer);

        if (query.EmployeeId is Guid employeeId)
        {
            rows = rows.Where(record => record.EmployeeId == employeeId);
        }

        if (query.ApprovalStatus is SicknessApprovalStatus status)
        {
            rows = rows.Where(record => record.ApprovalStatus == status);
        }

        if (query.AbsenceState is AbsenceState state)
        {
            rows = rows.Where(record => record.AbsenceState == state);
        }

        if (query.Kind is SicknessKind kind)
        {
            rows = rows.Where(record => record.Kind == kind);
        }

        if (query.ReturnToWorkPending is bool pending)
        {
            rows = pending
                ? rows.Where(record => record.RtwStatus == RtwStatus.Pending)
                : rows.Where(record => record.RtwStatus != RtwStatus.Pending);
        }

        // An absence already under way belongs in this month's list. Filtering
        // on the start date alone loses exactly the people still off.
        if (query.From is DateOnly from)
        {
            rows = rows.Where(record => (record.EndDate ?? today) >= from);
        }

        if (query.To is DateOnly to)
        {
            rows = rows.Where(record => record.StartDate <= to);
        }

        // Department and name go into SQL rather than being sieved in memory.
        // Both are joins the database can do, and doing them here is what
        // keeps the read below from being the whole table.
        if (query.DepartmentId is Guid departmentId)
        {
            rows = rows.Where(record => dbContext.Employees
                .Any(employee => employee.Id == record.EmployeeId
                    && employee.DepartmentId == departmentId));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string needle = $"%{query.Search.Trim()}%";

            rows = rows.Where(record => dbContext.Employees
                .Any(employee => employee.Id == record.EmployeeId
                    && EF.Functions.ILike(
                        employee.FirstName + " " + employee.LastName, needle)));
        }

        rows = rows
            .OrderByDescending(record => record.StartDate)
            .ThenByDescending(record => record.ReportedAt);

        // Fit-note status and long-term both depend on today's date and on the
        // documents in a jsonb column, so neither can be asked of SQL. Only
        // when one is requested does this read past a page — and then it is
        // still bounded by whatever else the caller filtered on.
        bool derived = query.FitNoteOutstanding is not null || query.LongTerm is not null;

        if (!derived)
        {
            int total = await rows.CountAsync(cancellationToken);

            List<SicknessRecord> page = await rows
                .Skip(query.Skip)
                .Take(query.PageSize)
                .ToListAsync(cancellationToken);

            return new PagedResult<SicknessRecordDto>
            {
                Items = await DescribeAsync(
                    page, today, canViewMedical, includeReasonDetail, cancellationToken),
                Page = query.Page,
                PageSize = query.PageSize,
                TotalItems = total,
            };
        }

        List<SicknessRecordDto> described = await DescribeAsync(
            await rows.ToListAsync(cancellationToken),
            today,
            canViewMedical,
            includeReasonDetail,
            cancellationToken);

        if (query.FitNoteOutstanding is bool chase)
        {
            described = [.. described.Where(record =>
                FitNotes.IsOutstanding(record.FitNoteStatus) == chase)];
        }

        if (query.LongTerm is bool longTerm)
        {
            described = [.. described.Where(record => record.LongTerm == longTerm)];
        }

        // Paged after the derived filters, not before: a page of twenty-five
        // taken first and then filtered down to four is a list that looks
        // empty while the next page is full.
        return new PagedResult<SicknessRecordDto>
        {
            Items = [.. described.Skip(query.Skip).Take(query.PageSize)],
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = described.Count,
        };
    }

    public async Task<SicknessRecordDto?> GetAsync(
        Guid id,
        Viewer viewer,
        bool canViewMedical = false,
        bool includeReasonDetail = false,
        CancellationToken cancellationToken = default)
    {
        // Out of reach reads as not found. "You may not see this" confirms the absence
        // exists, which on a sickness record is most of what somebody fishing wanted.
        SicknessRecord? record = await Narrow(
                dbContext.SicknessRecords.AsNoTracking(), viewer)
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

        if (record is null)
        {
            return null;
        }

        return (await DescribeAsync(
            [record],
            await TodayAsync(cancellationToken),
            canViewMedical,
            includeReasonDetail,
            cancellationToken))[0];
    }

    public async Task<MedicalDetailDto?> MedicalDetailAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // Narrowed before the id, like every other read here: out of reach is not found,
        // because "you may not see this" confirms the absence exists.
        SicknessRecord? record = await Narrow(
                dbContext.SicknessRecords.AsNoTracking(), viewer)
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

        if (record is null)
        {
            return null;
        }

        string who = (await PeopleAsync(cancellationToken))
            .GetValueOrDefault(record.EmployeeId)?.Name ?? "Unknown";

        // Recorded before it is returned, and saved, so the row exists whether or not the
        // response ever reaches the screen. An access log written optimistically after
        // the fact is not an access log.
        audit.Record(
            AuditAction.View,
            "time-payroll.sickness",
            $"Read the medical detail of {who}'s absence from {record.StartDate:d MMM yyyy}",
            entityId: record.Id,
            entityType: nameof(SicknessRecord));

        await dbContext.SaveChangesAsync(cancellationToken);

        return new MedicalDetailDto
        {
            Id = record.Id,
            EmployeeId = record.EmployeeId,
            EmployeeName = who,
            Reason = record.Reason,
            ReasonDetail = record.ReasonDetail,
            Hospitalised = record.Hospitalised,
        };
    }

    public async Task<SicknessSummaryDto> SummaryAsync(
        SicknessSummaryQuery query,
        Viewer viewer,
        bool canViewMedical = false,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        DateOnly start = query.From ?? DateOnly.MinValue;

        // Today, not the end of time. Without an upper bound an absence booked for next
        // month counted as an episode now — and its spell length came out negative,
        // because a spell is measured to today and today is before it started. That
        // dragged the average down and there was no filter that could exclude it.
        DateOnly end = query.To ?? today;

        // Counted over what the caller may see. "The company lost 40 days" and "my team
        // lost 40 days" are different claims, and these tiles sit above a list that only
        // shows what this caller may see.
        List<SicknessRecord> records = await CountingAsync(
            start, today, viewer, end, query.DepartmentId, query.BranchId, cancellationToken);

        IReadOnlyDictionary<Guid, IReadOnlySet<DayOfWeek>> patterns =
            await PatternsAsync(cancellationToken);

        IReadOnlyDictionary<Guid, Person> people = await PeopleAsync(cancellationToken);
        IReadOnlySet<DateOnly> holidays = await HolidaysAsync(cancellationToken);
        int longTermDays = await LongTermDaysAsync(cancellationToken);

        // Fit-note status is the one figure that cannot be read off the record, so the
        // descriptions are needed for it and are keyed back by id rather than recomputed
        // per department. Medical detail is never wanted here: the breakdown by reason
        // reads record.Reason directly, under its own check below.
        Dictionary<Guid, SicknessRecordDto> described =
            (await DescribeAsync(
                records, today, canViewMedical: false, includeReasonDetail: false, cancellationToken))
                .ToDictionary(record => record.Id);

        List<AbsenceFact> facts =
        [
            .. records.Select(record => new AbsenceFact
            {
                Record = record,
                DepartmentId = people.GetValueOrDefault(record.EmployeeId)?.DepartmentId,
                Lost = Absences.WorkingDaysLost(
                    record, today, Pattern(patterns, record.EmployeeId), holidays),
                ByMonth = Absences.WorkingDaysLostByMonth(
                    record, today, Pattern(patterns, record.EmployeeId), holidays),
                LongTerm = Absences.IsLongTerm(record, today, longTermDays),
                FitNoteOutstanding = described.TryGetValue(record.Id, out SicknessRecordDto? shown)
                    && FitNotes.IsOutstanding(shown.FitNoteStatus),
                AsOf = today,
            }),
        ];

        // The window the rate and the cost are both measured over. Where no start was
        // asked for it runs from the earliest absence on file, so the denominator covers
        // the same stretch as the numerator rather than all of recorded time.
        DateOnly measuredFrom = query.From
            ?? facts.Select(fact => fact.Record.StartDate).DefaultIfEmpty(end).Min();

        decimal workingDays = WorkingDaysBetween(measuredFrom, end, holidays);

        Headcounts headcount = await HeadcountByDepartmentAsync(
            query.DepartmentId, query.BranchId, cancellationToken);

        // One call for the whole window, then grouped by department here. Asking the pay
        // engine once per department would price the same absences again for every row.
        SickPayPeriodDto priced = await sickPay.ForPeriodAsync(
            new SickPayPeriodQuery
            {
                From = measuredFrom,
                To = end,
                DepartmentId = query.DepartmentId,
                BranchId = query.BranchId,
            },
            viewer,
            cancellationToken);

        IReadOnlyList<DepartmentName> departments = await SummaryDepartmentsAsync(
            viewer, query.DepartmentId, cancellationToken);

        Block whole = Figures(
            facts, priced.People, headcount.Total, workingDays, canViewMedical);

        return new SicknessSummaryDto
        {
            AsOf = today,
            From = query.From,
            To = query.To,
            Episodes = whole.Episodes,
            People = whole.People,
            DaysLost = whole.DaysLost,
            AverageSpellDays = whole.AverageSpellDays,
            AbsenceRatePercent = whole.AbsenceRatePercent,
            Ongoing = whole.Ongoing,
            AwaitingApproval = whole.AwaitingApproval,
            FitNotesOutstanding = whole.FitNotesOutstanding,
            ReturnToWorkDue = whole.ReturnToWorkDue,
            LongTerm = whole.LongTerm,
            ShortTerm = whole.ShortTerm,
            Currency = priced.Currency,
            Cost = whole.Cost,
            DaysByMonth = whole.DaysByMonth,
            DaysByReason = whole.DaysByReason,
            ByDepartment =
            [
                .. Departmental(
                    facts, priced.People, headcount, workingDays, departments, canViewMedical),
            ],
        };
    }

    // The same arithmetic for the company and for one department, so a row and the total
    // above it cannot be worked out two different ways.
    private Block Figures(
        IReadOnlyList<AbsenceFact> facts,
        IReadOnlyList<SickPayPersonDto> priced,
        int headcount,
        decimal workingDays,
        bool canViewMedical)
    {
        decimal daysLost = facts.Sum(fact => fact.Lost);

        // The denominator is everybody's working days over the period, so the
        // rate reads as "this share of available time was lost".
        decimal available = headcount * workingDays;

        Dictionary<DateOnly, decimal> byMonth = [];

        foreach (MonthDaysLost part in facts.SelectMany(fact => fact.ByMonth))
        {
            byMonth[part.Month] = byMonth.GetValueOrDefault(part.Month) + part.Days;
        }

        return new Block
        {
            Episodes = facts.Count,
            People = facts.Select(fact => fact.Record.EmployeeId).Distinct().Count(),
            DaysLost = Round(daysLost),
            AverageSpellDays = facts.Count == 0
                ? 0m
                : Math.Round(
                    facts.Sum(fact => (decimal)Absences.SpellLength(fact.Record, fact.AsOf))
                        / facts.Count,
                    1,
                    MidpointRounding.AwayFromZero),
            AbsenceRatePercent = available <= 0m
                ? 0m
                : Math.Round(daysLost / available * 100m, 1, MidpointRounding.AwayFromZero),
            Ongoing = facts.Count(fact => fact.Record.AbsenceState == AbsenceState.Ongoing),
            AwaitingApproval = facts.Count(
                fact => fact.Record.ApprovalStatus == SicknessApprovalStatus.AwaitingApproval),
            FitNotesOutstanding = facts.Count(fact => fact.FitNoteOutstanding),
            ReturnToWorkDue = facts.Count(fact => fact.Record.RtwStatus == RtwStatus.Pending),
            LongTerm = new CountAndDaysDto
            {
                Count = facts.Count(fact => fact.LongTerm),
                Days = Round(facts.Where(fact => fact.LongTerm).Sum(fact => fact.Lost)),
            },
            ShortTerm = new CountAndDaysDto
            {
                Count = facts.Count(fact => !fact.LongTerm),
                Days = Round(facts.Where(fact => !fact.LongTerm).Sum(fact => fact.Lost)),
            },
            Cost = new SicknessCostDto
            {
                CompanyAmount = Round(priced.Sum(line => line.CompanyAmount)),
                StatutoryAmount = Round(priced.Sum(line => line.StatutoryAmount)),
                Total = Round(priced.Sum(line => line.CompanyAmount + line.StatutoryAmount)),
                DaysPaid = Round(priced.Sum(line => line.DaysPaid)),
            },
            DaysByMonth =
            [
                .. byMonth
                    .OrderBy(entry => entry.Key)
                    .Select(entry => new SicknessMonthDto
                    {
                        Month = entry.Key.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                        Label = entry.Key.ToString("MMM yyyy", CultureInfo.InvariantCulture),
                        Days = Round(entry.Value),
                    }),
            ],

            // Withheld whole rather than returned empty. An empty list would read as "no
            // absence had a reason recorded", which is a different and untrue statement.
            DaysByReason = canViewMedical
                ?
                [
                    .. facts
                        .GroupBy(fact => fact.Record.Reason)
                        .Select(group => new SicknessReasonDto
                        {
                            Reason = group.Key,
                            Label = Reasons.Label(group.Key),
                            Episodes = group.Count(),
                            Days = Round(group.Sum(fact => fact.Lost)),
                        })
                        .OrderByDescending(entry => entry.Days)
                        .ThenBy(entry => entry.Label, StringComparer.Ordinal),
                ]
                : null,
        };
    }

    // One row per department the caller reaches, plus the people in none when there are
    // any — the same rule the report summaries follow, so the rows add up to the total
    // above them and a department that has had no absence at all still appears.
    private IEnumerable<SicknessDepartmentDto> Departmental(
        IReadOnlyList<AbsenceFact> facts,
        IReadOnlyList<SickPayPersonDto> priced,
        Headcounts headcount,
        decimal workingDays,
        IReadOnlyList<DepartmentName> departments,
        bool canViewMedical)
    {
        foreach (DepartmentName department in departments)
        {
            yield return Row(
                department.Id,
                department.Name,
                [.. facts.Where(fact => fact.DepartmentId == department.Id)],
                [.. priced.Where(line => line.DepartmentId == department.Id)],
                headcount.Of(department.Id));
        }

        List<AbsenceFact> unassigned = [.. facts.Where(fact => fact.DepartmentId is null)];

        if (unassigned.Count > 0)
        {
            yield return Row(
                null,
                NoDepartment,
                unassigned,
                [.. priced.Where(line => line.DepartmentId is null)],
                headcount.Of(null));
        }

        SicknessDepartmentDto Row(
            Guid? id,
            string name,
            IReadOnlyList<AbsenceFact> theirs,
            IReadOnlyList<SickPayPersonDto> theirCost,
            int theirHeadcount)
        {
            Block block = Figures(
                theirs, theirCost, theirHeadcount, workingDays, canViewMedical);

            return new SicknessDepartmentDto
            {
                DepartmentId = id,
                Name = name,
                Episodes = block.Episodes,
                People = block.People,
                DaysLost = block.DaysLost,
                AverageSpellDays = block.AverageSpellDays,
                AbsenceRatePercent = block.AbsenceRatePercent,
                Ongoing = block.Ongoing,
                AwaitingApproval = block.AwaitingApproval,
                FitNotesOutstanding = block.FitNotesOutstanding,
                ReturnToWorkDue = block.ReturnToWorkDue,
                LongTerm = block.LongTerm,
                ShortTerm = block.ShortTerm,
                Cost = block.Cost,
                DaysByMonth = block.DaysByMonth,
                DaysByReason = block.DaysByReason,
            };
        }
    }

    private const string NoDepartment = "No department";

    // In-post headcount per department, which is the denominator each row's rate is
    // worked out against. Narrowed the same way the absences are, so a branch-filtered
    // rate is that branch's people over that branch's absence.
    private async Task<Headcounts> HeadcountByDepartmentAsync(
        Guid? departmentId,
        Guid? branchId,
        CancellationToken cancellationToken)
    {
        IQueryable<Employee> employees = dbContext.Employees
            .AsNoTracking()
            .Where(employee => EmployeeLifecycle.InPost.Contains(employee.Status));

        if (departmentId is Guid department)
        {
            employees = employees.Where(employee => employee.DepartmentId == department);
        }

        if (branchId is Guid branch)
        {
            employees = employees.Where(employee => employee.BranchId == branch);
        }

        var counted = await employees
            .GroupBy(employee => employee.DepartmentId)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);

        // The people in no department are counted apart rather than under a null key,
        // because a Guid? is not allowed as a dictionary key.
        return new Headcounts(
            counted
                .Where(row => row.Key is not null)
                .ToDictionary(row => row.Key!.Value, row => row.Count),
            counted.Where(row => row.Key is null).Sum(row => row.Count));
    }

    private async Task<IReadOnlyList<DepartmentName>> SummaryDepartmentsAsync(
        Viewer viewer,
        Guid? only,
        CancellationToken cancellationToken)
    {
        IQueryable<Domain.Organisation.Department> departments =
            dbContext.Departments.AsNoTracking();

        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> theirs = reach.DepartmentIdsOf(viewer);
            departments = departments.Where(department => theirs.Contains(department.Id));
        }

        if (only is Guid one)
        {
            departments = departments.Where(department => department.Id == one);
        }

        return await departments
            .OrderBy(department => department.Name)
            .Select(department => new DepartmentName(department.Id, department.Name))
            .ToListAsync(cancellationToken);
    }

    private sealed record DepartmentName(Guid Id, string Name);

    private sealed record Headcounts(IReadOnlyDictionary<Guid, int> ByDepartment, int Unassigned)
    {
        public int Total => ByDepartment.Values.Sum() + Unassigned;

        public int Of(Guid? departmentId) => departmentId is Guid id
            ? ByDepartment.GetValueOrDefault(id)
            : Unassigned;
    }

    // One absence with everything derived from it worked out once, because each figure is
    // needed for the company and again for the department it sits in.
    private sealed record AbsenceFact
    {
        public required SicknessRecord Record { get; init; }

        public required Guid? DepartmentId { get; init; }

        public required decimal Lost { get; init; }

        public required IReadOnlyList<MonthDaysLost> ByMonth { get; init; }

        public required bool LongTerm { get; init; }

        public required bool FitNoteOutstanding { get; init; }

        // The day an ongoing spell is measured to. Carried rather than passed alongside,
        // so the average cannot be taken against a different today from the days lost.
        public required DateOnly AsOf { get; init; }
    }

    private sealed record Block
    {
        public required int Episodes { get; init; }

        public required int People { get; init; }

        public required decimal DaysLost { get; init; }

        public required decimal AverageSpellDays { get; init; }

        public required decimal AbsenceRatePercent { get; init; }

        public required int Ongoing { get; init; }

        public required int AwaitingApproval { get; init; }

        public required int FitNotesOutstanding { get; init; }

        public required int ReturnToWorkDue { get; init; }

        public required CountAndDaysDto LongTerm { get; init; }

        public required CountAndDaysDto ShortTerm { get; init; }

        public required SicknessCostDto Cost { get; init; }

        public required IReadOnlyList<SicknessMonthDto> DaysByMonth { get; init; }

        public IReadOnlyList<SicknessReasonDto>? DaysByReason { get; init; }
    }

    public async Task<IReadOnlyList<SicknessAlertDto>> AlertsAsync(
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);

        List<SicknessRecord> records = await CountingAsync(
            DateOnly.MinValue, today, viewer, cancellationToken: cancellationToken);

        List<SicknessRecordDto> described =
            await DescribeAsync(
                records, today, canViewMedical: false, includeReasonDetail: false, cancellationToken);

        List<SicknessAlertDto> alerts = [];

        foreach (SicknessRecordDto record in described)
        {
            bool stillOff = record.AbsenceState == AbsenceState.Ongoing;

            if (FitNotes.IsOutstanding(record.FitNoteStatus))
            {
                alerts.Add(Alert(
                    record,
                    SicknessAlertKind.FitNoteOutstanding,
                    record.FitNoteStatus == FitNoteStatus.Expired
                        ? $"{record.EmployeeName} — fit note expired, {record.SpellDays} days off"
                        : $"{record.EmployeeName} — fit note outstanding after {record.SpellDays} days",

                    // Still off and still unevidenced is the one to ring today.
                    urgent: stillOff));
            }

            if (record.ReturnToWork.Overdue)
            {
                alerts.Add(Alert(
                    record,
                    SicknessAlertKind.ReturnToWorkOverdue,
                    $"{record.EmployeeName} — return-to-work not completed",
                    urgent: false));
            }

            if (record.LongTerm && stillOff)
            {
                alerts.Add(Alert(
                    record,
                    SicknessAlertKind.LongTermAbsence,
                    $"{record.EmployeeName} — off {record.SpellDays} days and counting",
                    urgent: true));
            }

            if (record.ApprovalStatus == SicknessApprovalStatus.AwaitingApproval)
            {
                alerts.Add(Alert(
                    record,
                    SicknessAlertKind.AwaitingApproval,
                    $"{record.EmployeeName} — absence waiting for a decision",
                    urgent: false));
            }
        }

        return [.. alerts
            .OrderByDescending(alert => alert.Urgent)
            .ThenBy(alert => alert.StartDate)];
    }

    private static SicknessAlertDto Alert(
        SicknessRecordDto record,
        SicknessAlertKind kind,
        string message,
        bool urgent) => new()
        {
            RecordId = record.Id,
            EmployeeId = record.EmployeeId,
            EmployeeName = record.EmployeeName,
            Kind = kind,
            Message = message,
            Urgent = urgent,
            StartDate = record.StartDate,
        };

    // ── writing ─────────────────────────────────────────────────────────────

    public async Task<SicknessResult> ReportMineAsync(
        SelfSicknessRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return SicknessResult.Failed(SicknessOutcome.EmployeeNotFound);
        }

        // Rewritten onto the full shape rather than given a path of its own, so one
        // route cannot drift from the other: the overlap check, the return-to-work and
        // the scheme lookup are all the same code reporting an absence has always run.
        return await ReportAsync(
            new SicknessRequest
            {
                EmployeeId = me,
                Kind = request.Kind,
                StartDate = request.StartDate,
                StartPortion = request.StartPortion,
                LeftWorkAt = request.LeftWorkAt,
                EndDate = request.EndDate,
                EndPortion = request.EndPortion,
                OvernightShift = request.OvernightShift,
                ExpectedReturnDate = request.ExpectedReturnDate,
                Reason = request.Reason,
                ReasonDetail = request.ReasonDetail,
                SignatureFileId = request.SignatureFileId,

                // Who said so, which the absence report itself records. HR reading the
                // register can tell a self-report from one a manager logged.
                Source = SicknessSource.Self,
            },
            cancellationToken);
    }

    public async Task<PagedResult<SicknessRecordDto>> ListMineAsync(
        SicknessQuery query,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return new PagedResult<SicknessRecordDto>
            {
                Items = [],
                Page = query.Page,
                PageSize = query.PageSize,
                TotalItems = 0,
            };
        }

        // Said twice on purpose. The query is pinned to them, and the viewer narrows to
        // them as well — so the answer does not depend on the filter still being here if
        // somebody edits this method later.
        return await ListAsync(
            query with { EmployeeId = me },
            Viewer.Themselves(me),

            // Their own words about themselves. Withholding them from the person who
            // wrote them would be theatre, and the screen has to show somebody what they
            // told the company they were off with.
            canViewMedical: true,

            // Their own words, about them, written by them. Withholding them from the
            // person they are about would be theatre, and there is nobody for them to
            // account to for reading it.
            includeReasonDetail: true,
            cancellationToken);
    }

    public async Task<SicknessResult> AddMyDocumentAsync(
        Guid id,
        SicknessDocumentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return SicknessResult.Failed(SicknessOutcome.EmployeeNotFound);
        }

        // Not theirs reads as not found rather than as refused, the same way the leave
        // register answers: "you may not touch absence 7c4f" tells somebody an absence
        // 7c4f exists, which on this table is already more than they should learn.
        if (!await dbContext.SicknessRecords
            .AnyAsync(record => record.Id == id && record.EmployeeId == me, cancellationToken))
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        // Every other rule — the document name, the fit-note dates, the recalculation —
        // is the one HR's own route applies.
        return await AddDocumentAsync(id, request, cancellationToken);
    }

    public async Task<SicknessResult> ReturnMineAsync(
        Guid id,
        ReturnRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return SicknessResult.Failed(SicknessOutcome.EmployeeNotFound);
        }

        if (!await dbContext.SicknessRecords
            .AnyAsync(record => record.Id == id && record.EmployeeId == me, cancellationToken))
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        // Closing the absence is all they may do. Whether the return-to-work conversation
        // happened, and what was said in it, is the manager's to record — ReturnAsync only
        // opens it, and CompleteReturnToWorkAsync stays behind the module grant.
        return await ReturnAsync(id, request, cancellationToken);
    }

    public async Task<SicknessResult> ReportAsync(
        SicknessRequest request,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);

        if (request.EndDate is DateOnly end && end < request.StartDate)
        {
            return SicknessResult.Failed(SicknessOutcome.EndBeforeStart);
        }

        if (!await dbContext.Employees.AnyAsync(
            employee => employee.Id == request.EmployeeId
                && employee.Status != EmployeeStatus.Deleted,
            cancellationToken))
        {
            return SicknessResult.Failed(SicknessOutcome.EmployeeNotFound);
        }

        if (await OverlapsAsync(request.EmployeeId, request, null, today, cancellationToken))
        {
            return SicknessResult.Failed(SicknessOutcome.OverlapsAnother);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        Guid? actor = await currentEmployee.IdAsync(cancellationToken);

        SicknessRecord record = new()
        {
            Id = Guid.NewGuid(),
            TenantId = currentTenant.TenantId ?? Guid.Empty,
            EmployeeId = request.EmployeeId,
            ReportedByEmployeeId = actor,
            ReportedByName = actor is Guid who ? NameOf(await PeopleAsync(cancellationToken), who) : null,
            ReportedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        Apply(record, request, now);
        await OpenReturnToWorkAsync(record, today, cancellationToken);

        dbContext.SicknessRecords.Add(record);

        await dbContext.SaveChangesAsync(cancellationToken);

        if (await StartChainAsync(record, request.SignatureFileId, cancellationToken)
            is ApprovalResult refused)
        {
            // Withdrawn rather than left standing, which is the opposite of what this
            // method does for a chain nobody can run — see StartChainAsync. The absence
            // is a fact that has happened and normally outranks a misconfigured workflow,
            // but a declaration the company asked the reporter for is not misconfiguration
            // and the reporter is the one person who can supply it.
            dbContext.SicknessRecords.Remove(record);
            await dbContext.SaveChangesAsync(cancellationToken);

            return SicknessResult.Failed(
                ApprovalStartFailures.NeedsSignature(refused.Outcome)
                    ? SicknessOutcome.SignatureRequired
                    : SicknessOutcome.CouldNotStartApproval,
                refused.Reason);
        }

        await TellAboutSicknessAsync(record, cancellationToken);

        return await OkAsync(record, today, cancellationToken);
    }

    // Whoever the scheme's notifyOnSick list names.
    //
    // After the chain has started, not before, because the list can ask for "the
    // approver" and until StartChainAsync has run there is no chain to read one from.
    private async Task TellAboutSicknessAsync(
        SicknessRecord record,
        CancellationToken cancellationToken)
    {
        SicknessRules governing = await rules.ForAsync(
            record.EmployeeId, record.StartDate, cancellationToken);

        string name = await notifier.NameOfAsync(record.EmployeeId, cancellationToken);

        await notifier.NotifyAsync(
            governing.NotifyOnSick,
            new Notifications.SchemeNotifier.SchemeNotice
            {
                Kind = Domain.Notifications.NotificationKind.SicknessReported,
                Severity = Domain.Notifications.NotificationSeverity.Warning,
                SubjectEmployeeId = record.EmployeeId,
                SubjectId = record.Id,
                SubjectType = SicknessSubject.Type,
                Title = $"{name} reported sick",

                // The dates and nothing else. The same rule the approval summary
                // follows: a bell read by a manager, a payroll clerk and an HR admin
                // is not where somebody's diagnosis belongs.
                Body = Describe(record),
                Href = ClientRoutes.SicknessRecord(record.Id),
                ApprovalSubjectType = SicknessSubject.Type,
                ApprovalSubjectId = record.Id,
            },
            cancellationToken);
    }

    // Hands the absence to whatever chain the company configured for sickness.
    //
    // Where no chain exists the record is left exactly as before: AwaitingApproval, for
    // somebody to accept through the module's own approve and reject endpoints. That is
    // the flow the sickness screens already use, and this must not quietly replace it —
    // the chain is an addition for companies that want one, not a new requirement.
    //
    // A chain that exists but cannot run is treated the same way rather than unwinding
    // the record. Leave withdraws a booking in that case because the days are the point;
    // here the person is already off, and deleting the only record of it to punish a
    // misconfigured workflow would lose the fact entirely.
    //
    // The exception is a requirement the reporter can satisfy — a declaration the company
    // asked them to sign. Returning the failure rather than swallowing it is what lets
    // CreateAsync refuse those: the rest still fall through, because an administrator has
    // to fix them and the person reporting the absence cannot.
    private async Task<ApprovalResult?> StartChainAsync(
        SicknessRecord record,
        Guid? signatureFileId,
        CancellationToken cancellationToken)
    {
        ApprovalResult chain = await approvals.StartAsync(
            new StartApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.SicknessAbsence,
                SubjectType = SicknessSubject.Type,
                SubjectId = record.Id,
                SubjectEmployeeId = record.EmployeeId,

                // The reason category, never the detail. "Sickness absence" is what
                // every other screen shows deliberately, and an approval register is
                // read by people who have no business knowing the diagnosis.
                Title = "Sickness absence",
                Summary = Describe(record),
                SignatureFileId = signatureFileId,
            },
            cancellationToken);

        if (!chain.Succeeded)
        {
            return ApprovalStartFailures.SubmitterCanFix(chain.Outcome) ? chain : null;
        }

        record.ApprovalInstanceId = chain.Approval!.Id;

        await dbContext.SaveChangesAsync(cancellationToken);

        return null;
    }

    // Dates and length only. The reason is deliberately absent: an approver decides
    // whether the absence is accepted, which does not require knowing what was wrong.
    private static string Describe(SicknessRecord record) =>
        record.EndDate is DateOnly end
            ? $"{record.StartDate:dd MMM yyyy} to {end:dd MMM yyyy}"
            : $"From {record.StartDate:dd MMM yyyy}, ongoing";

    public async Task<SicknessResult> UpdateAsync(
        Guid id,
        SicknessRequest request,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        SicknessRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        if (request.EndDate is DateOnly end && end < request.StartDate)
        {
            return SicknessResult.Failed(SicknessOutcome.EndBeforeStart);
        }

        if (await OverlapsAsync(record.EmployeeId, request, id, today, cancellationToken))
        {
            return SicknessResult.Failed(SicknessOutcome.OverlapsAnother);
        }

        Apply(record, request, timeProvider.GetUtcNow(), keepWrittenReason: true);

        if (record.RtwStatus == RtwStatus.NotDue)
        {
            await OpenReturnToWorkAsync(record, today, cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return await OkAsync(record, today, cancellationToken);
    }

    public async Task<SicknessResult> ApproveAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        await DecideAsync(id, SicknessApprovalStatus.Approved, null, cancellationToken);

    public async Task<SicknessResult> RejectAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(reason)
            ? SicknessResult.Failed(SicknessOutcome.ReasonRequired)
            : await DecideAsync(id, SicknessApprovalStatus.Rejected, reason, cancellationToken);

    public async Task<SicknessResult> CancelAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(reason)
            ? SicknessResult.Failed(SicknessOutcome.ReasonRequired)
            : await DecideAsync(id, SicknessApprovalStatus.Cancelled, reason, cancellationToken);

    private async Task<SicknessResult> DecideAsync(
        Guid id,
        SicknessApprovalStatus decision,
        string? reason,
        CancellationToken cancellationToken)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        SicknessRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        SicknessRefusal refusal = decision switch
        {
            SicknessApprovalStatus.Approved => SicknessLifecycle.CanApprove(record),
            SicknessApprovalStatus.Rejected => SicknessLifecycle.CanReject(record),
            _ => SicknessLifecycle.CanCancel(record),
        };

        if (refusal != SicknessRefusal.None)
        {
            return SicknessResult.Refused(refusal);
        }

        record.ApprovalStatus = decision;
        record.UpdatedAt = timeProvider.GetUtcNow();

        if (reason is not null)
        {
            record.RtwNotes = string.IsNullOrWhiteSpace(record.RtwNotes)
                ? reason.Trim()
                : $"{record.RtwNotes}\n{reason.Trim()}";
        }

        // Nobody owes a return-to-work for an absence that did not happen.
        if (decision is SicknessApprovalStatus.Rejected or SicknessApprovalStatus.Cancelled)
        {
            record.RtwStatus = RtwStatus.NotDue;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return await OkAsync(record, today, cancellationToken);
    }

    public async Task<SicknessResult> ReturnAsync(
        Guid id,
        ReturnRequest request,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        SicknessRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        SicknessRefusal refusal = SicknessLifecycle.CanReturn(
            record, request.LastSickDay, request.ReturnDate);

        if (refusal != SicknessRefusal.None)
        {
            return SicknessResult.Refused(refusal);
        }

        record.EndDate = request.LastSickDay;
        record.EndPortion = request.LastDayPortion;
        record.AbsenceState = AbsenceState.Returned;
        record.RtwReturnDate = request.ReturnDate;
        record.UpdatedAt = timeProvider.GetUtcNow();

        await OpenReturnToWorkAsync(record, today, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);

        // notifyOnReturn, which the builder describes as "notified after the employee
        // has returned to work" — so it fires here, where AbsenceState becomes
        // Returned, and not on CompleteReturnToWorkAsync, which is the interview being
        // recorded afterwards.
        SicknessRules governing = await rules.ForAsync(
            record.EmployeeId, record.StartDate, cancellationToken);

        string name = await notifier.NameOfAsync(record.EmployeeId, cancellationToken);

        await notifier.NotifyAsync(
            governing.NotifyOnReturn,
            new Notifications.SchemeNotifier.SchemeNotice
            {
                Kind = Domain.Notifications.NotificationKind.SicknessReturned,
                Severity = Domain.Notifications.NotificationSeverity.Success,
                SubjectEmployeeId = record.EmployeeId,
                SubjectId = record.Id,
                SubjectType = SicknessSubject.Type,
                Title = $"{name} has returned to work",
                Body = record.RtwStatus == RtwStatus.Pending
                    ? "Back at work — return-to-work interview still to be held."
                    : "Back at work.",
                Href = ClientRoutes.SicknessRecord(record.Id),
            },
            cancellationToken);

        return await OkAsync(record, today, cancellationToken);
    }

    public async Task<SicknessResult> CompleteReturnToWorkAsync(
        Guid id,
        ReturnToWorkRequest request,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        SicknessRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        SicknessRefusal refusal = SicknessLifecycle.CanCompleteReturnToWork(
            record, request.InterviewHeld, request.SafeToReturn);

        if (refusal != SicknessRefusal.None)
        {
            return SicknessResult.Refused(refusal);
        }

        record.RtwStatus = RtwStatus.Completed;
        record.RtwInterviewHeld = request.InterviewHeld;
        record.RtwInterviewDate = request.InterviewDate;
        record.RtwInterviewerEmployeeId = request.InterviewerEmployeeId;
        record.RtwSafeToReturn = request.SafeToReturn;
        record.RtwNotes = string.IsNullOrWhiteSpace(request.Notes) ? record.RtwNotes : request.Notes.Trim();
        record.RtwAdjustmentsRecommended = request.AdjustmentsRecommended;
        record.RtwOhReferralRecommended = request.OhReferralRecommended;
        record.RtwCompletedByEmployeeId = await currentEmployee.IdAsync(cancellationToken);
        record.RtwCompletedAt = timeProvider.GetUtcNow();
        record.UpdatedAt = record.RtwCompletedAt.Value;

        await dbContext.SaveChangesAsync(cancellationToken);

        return await OkAsync(record, today, cancellationToken);
    }

    public async Task<SicknessResult> AddDocumentAsync(
        Guid id,
        SicknessDocumentRequest request,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        SicknessRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return SicknessResult.Failed(SicknessOutcome.DocumentNameRequired);
        }

        // Replaced rather than mutated: the jsonb converter compares by
        // serialising, and an in-place Add on the existing list is not seen as
        // a change.
        record.Documents =
        [
            .. record.Documents,
            new SicknessDocument
            {
                Id = Guid.NewGuid(),
                Kind = request.Kind,
                Name = request.Name.Trim(),
                FileId = request.FileId,
                ValidFrom = request.ValidFrom,
                ValidTo = request.ValidTo,
                UploadedAt = timeProvider.GetUtcNow(),
                UploadedByEmployeeId = await currentEmployee.IdAsync(cancellationToken),
            },
        ];

        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return await OkAsync(record, today, cancellationToken);
    }

    public async Task<SicknessResult> ExcludeAsync(
        Guid id,
        ExclusionRequest request,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        SicknessRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        // A reason is the whole point. An exclusion with no stated ground is
        // indistinguishable from a score being quietly adjusted.
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return SicknessResult.Failed(SicknessOutcome.ReasonRequired);
        }

        record.ExclusionCategory = request.Category;
        record.ExclusionReason = request.Reason.Trim();
        record.ExclusionApprovedByEmployeeId = await currentEmployee.IdAsync(cancellationToken);
        record.ExclusionApprovedAt = timeProvider.GetUtcNow();
        record.UpdatedAt = record.ExclusionApprovedAt.Value;

        await dbContext.SaveChangesAsync(cancellationToken);

        return await OkAsync(record, today, cancellationToken);
    }

    public async Task<SicknessResult> ClearExclusionAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        SicknessRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return SicknessResult.Failed(SicknessOutcome.NotFound);
        }

        record.ExclusionCategory = null;
        record.ExclusionReason = null;
        record.ExclusionApprovedByEmployeeId = null;
        record.ExclusionApprovedAt = null;
        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return await OkAsync(record, today, cancellationToken);
    }

    // ── Bradford ────────────────────────────────────────────────────────────

    public async Task<BradfordDto> BradfordAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        BradfordSettings settings = await policies.BradfordAsync(cancellationToken);

        // Somebody out of reach scores as nothing recorded rather than as a refusal. The
        // score is quoted at people in meetings, so who may ask for it is exactly as
        // sensitive as the absences it is computed from.
        List<SicknessRecord> records = await Narrow(
                dbContext.SicknessRecords.AsNoTracking(), viewer)
            .Where(record => record.EmployeeId == employeeId
                && record.StartDate >= today.AddDays(-((settings.WindowWeeks * 7) + 400)))
            .ToListAsync(cancellationToken);

        BradfordResult result = BradfordFactor.Calculate(
            employeeId,
            records,
            today,
            settings,
            Pattern(await PatternsAsync(cancellationToken), employeeId),
            await HolidaysAsync(cancellationToken));

        return new BradfordDto
        {
            EmployeeId = employeeId,
            EmployeeName = NameOf(await PeopleAsync(cancellationToken), employeeId) ?? "Unknown",
            WindowStart = result.WindowStart,
            WindowEnd = result.WindowEnd,
            Spells = result.Spells,
            Days = result.Days,
            Score = result.Score,
            Action = result.Action,
            Band = result.Band,
            Episodes =
            [
                .. result.Episodes.Select(episode => new BradfordEpisodeDto
                {
                    Start = episode.Start,
                    End = episode.End,
                    Days = episode.Days,
                    Clipped = episode.Clipped,
                }),
            ],
            Excluded =
            [
                .. result.Excluded.Select(excluded => new BradfordExclusionDto
                {
                    RecordId = excluded.RecordId,
                    Reason = excluded.Reason,
                }),
            ],
        };
    }

    public async Task<IReadOnlyList<BradfordRowDto>> BradfordBoardAsync(
        BradfordBoardQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        BradfordSettings settings = await policies.BradfordAsync(cancellationToken);
        DateOnly earliest = today.AddDays(-((settings.WindowWeeks * 7) + 400));

        List<SicknessRecord> records = await Narrow(
                dbContext.SicknessRecords.AsNoTracking(), viewer)
            .Where(record => record.StartDate >= earliest)
            .ToListAsync(cancellationToken);

        IReadOnlyDictionary<Guid, Person> people = await PeopleAsync(cancellationToken);
        IReadOnlyDictionary<Guid, IReadOnlySet<DayOfWeek>> patterns = await PatternsAsync(cancellationToken);
        IReadOnlySet<DateOnly> holidays = await HolidaysAsync(cancellationToken);

        List<BradfordRowDto> board = [];

        // Only people with absence in the window. Everybody else scores zero,
        // and a board full of zeroes buries the handful of rows it exists to
        // surface.
        foreach (Guid employeeId in records.Select(record => record.EmployeeId).Distinct())
        {
            if (!people.TryGetValue(employeeId, out Person? person))
            {
                continue;
            }

            if (query.DepartmentId is Guid departmentId && person.DepartmentId != departmentId)
            {
                continue;
            }

            BradfordResult result = BradfordFactor.Calculate(
                employeeId, records, today, settings, Pattern(patterns, employeeId), holidays);

            if (result.Score <= 0m)
            {
                continue;
            }

            if (query.AtLeast is BradfordAction least && result.Action < least)
            {
                continue;
            }

            board.Add(new BradfordRowDto
            {
                EmployeeId = employeeId,
                EmployeeName = person.Name,
                DepartmentName = person.DepartmentName,
                Spells = result.Spells,
                Days = result.Days,
                Score = result.Score,
                Action = result.Action,
                Band = result.Band,
            });
        }

        return
        [
            .. board
                .OrderByDescending(row => row.Score)
                .ThenBy(row => row.EmployeeName, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Clamp(query.Limit, 1, 500)),
        ];
    }

    // ── shared ──────────────────────────────────────────────────────────────

    private Task<SicknessRecord?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.SicknessRecords.FirstOrDefaultAsync(record => record.Id == id, cancellationToken);

    private async Task<SicknessResult> OkAsync(
        SicknessRecord record,
        DateOnly today,
        CancellationToken cancellationToken) =>
        SicknessResult.Ok(
            // The echo of a write. Whoever just typed this detail may read it back
            // without it counting as an access somebody has to account for.
            (await DescribeAsync(
                [record], today, canViewMedical: true, includeReasonDetail: true, cancellationToken))[0]);

    // keepWrittenReason is for an update, and exists because the employee's own words are
    // no longer read back.
    //
    // Everything else on this request round-trips: a screen reads the absence, changes a
    // date and sends the rest back as it found it. ReasonDetail cannot, because it comes
    // back null from every read except the audited one — so a screen editing a date would
    // send it back empty and erase what somebody wrote, with nothing to notice by.
    //
    // Absent and null are the same thing over JSON and both mean "I was not told", so they
    // keep the saved text. An empty string is somebody clearing the box on purpose.
    private static void Apply(
        SicknessRecord record,
        SicknessRequest request,
        DateTimeOffset now,
        bool keepWrittenReason = false)
    {
        record.EmployeeId = request.EmployeeId;
        record.Kind = request.Kind;
        record.StartDate = request.StartDate;
        record.StartPortion = request.StartPortion;
        record.LeftWorkAt = request.LeftWorkAt;
        record.EndDate = request.EndDate;
        record.EndPortion = request.EndPortion;
        record.OvernightShift = request.OvernightShift;
        record.ExpectedReturnDate = request.ExpectedReturnDate;
        record.Reason = request.Reason;
        if (request.ReasonDetail is not null || !keepWrittenReason)
        {
            record.ReasonDetail = string.IsNullOrWhiteSpace(request.ReasonDetail)
                ? null
                : request.ReasonDetail.Trim();
        }
        record.Hospitalised = request.Hospitalised;
        record.NotifiedAt = request.NotifiedAt ?? now;
        record.Source = request.Source;
        record.LinkedRecordId = request.LinkedRecordId;
        record.AbsenceState = request.EndDate is null ? AbsenceState.Ongoing : AbsenceState.Returned;
        record.UpdatedAt = now;
    }

    // A return-to-work is owed the moment somebody is back, and whether it
    // needs an interview depends on the scheme they are on and how long they
    // were off.
    //
    // The trigger comes from the enrolment covering the day the absence began,
    // not today's: a company that changed its scheme in May has not changed
    // what was owed for an absence in March. Somebody on no scheme gets the
    // statutory default, which is an interview every time — see
    // SicknessRules.Statutory for why that matters more than it looks.
    private async Task OpenReturnToWorkAsync(
        SicknessRecord record,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        if (record.AbsenceState != AbsenceState.Returned
            || !SicknessLifecycle.Counts(record.ApprovalStatus))
        {
            return;
        }

        SicknessRules governing = await rules.ForAsync(
            record.EmployeeId, record.StartDate, cancellationToken);

        // Opened whichever way the trigger falls. "No interview required" is not
        // "no return to work": somebody is still coming back, and this record is
        // what says they did and when.
        record.RtwStatus = RtwStatus.Pending;
        record.RtwLastSickDay = record.EndDate;
        record.RtwInterviewRequired = SicknessLifecycle.InterviewRequired(
            governing.Interview,
            Absences.SpellLength(record, today),
            governing.InterviewAfterDays);
    }

    // The same person off over the same days twice. Checked against what
    // counts, so a cancelled record does not block the corrected one that
    // replaces it.
    private async Task<bool> OverlapsAsync(
        Guid employeeId,
        SicknessRequest request,
        Guid? ignoring,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        DateOnly start = request.StartDate;
        DateOnly end = request.EndDate ?? today;

        List<SicknessRecord> theirs = await dbContext.SicknessRecords
            .AsNoTracking()
            .Where(record => record.EmployeeId == employeeId
                && (record.ApprovalStatus == SicknessApprovalStatus.AwaitingApproval
                    || record.ApprovalStatus == SicknessApprovalStatus.Approved))
            .ToListAsync(cancellationToken);

        return theirs.Exists(record =>
            record.Id != ignoring
            && record.StartDate <= end
            && (record.EndDate ?? today) >= start);
    }

    // The records the figures are counted from: approved, or awaiting a decision, and
    // overlapping the window.
    //
    // `to`, `departmentId` and `branchId` are null for the alerts read, which is about
    // everything outstanding rather than a period — narrowing it would hide a fit note
    // that is owed on an absence outside whatever window somebody last looked at.
    private async Task<List<SicknessRecord>> CountingAsync(
        DateOnly from,
        DateOnly today,
        Viewer viewer,
        DateOnly? to = null,
        Guid? departmentId = null,
        Guid? branchId = null,
        CancellationToken cancellationToken = default)
    {
        IQueryable<SicknessRecord> records =
            Narrow(dbContext.SicknessRecords.AsNoTracking(), viewer)
                .Where(record =>
                    (record.ApprovalStatus == SicknessApprovalStatus.AwaitingApproval
                        || record.ApprovalStatus == SicknessApprovalStatus.Approved)
                    && (record.EndDate ?? today) >= from);

        if (to is DateOnly end)
        {
            records = records.Where(record => record.StartDate <= end);
        }

        // Against the employee rather than the record, because an absence does not carry
        // either — and the department somebody is in now is the one the figures are
        // about, the same way the leave breakdown reads it.
        if (departmentId is Guid department)
        {
            IQueryable<Guid> inDepartment = dbContext.Employees
                .Where(employee => employee.DepartmentId == department)
                .Select(employee => employee.Id);

            records = records.Where(record => inDepartment.Contains(record.EmployeeId));
        }

        if (branchId is Guid branch)
        {
            IQueryable<Guid> inBranch = dbContext.Employees
                .Where(employee => employee.BranchId == branch)
                .Select(employee => employee.Id);

            records = records.Where(record => inBranch.Contains(record.EmployeeId));
        }

        return await records.ToListAsync(cancellationToken);
    }

    private async Task<List<SicknessRecordDto>> DescribeAsync(
        IReadOnlyList<SicknessRecord> records,
        DateOnly today,
        bool canViewMedical,
        bool includeReasonDetail,
        CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return [];
        }

        IReadOnlyDictionary<Guid, Person> people = await PeopleAsync(cancellationToken);
        IReadOnlyDictionary<Guid, IReadOnlySet<DayOfWeek>> patterns = await PatternsAsync(cancellationToken);
        IReadOnlySet<DateOnly> holidays = await HolidaysAsync(cancellationToken);

        // Two queries for the whole page, whatever its size — the self-certification
        // window is a scheme setting and this list is the screen that shows whether a
        // fit note is owed. Resolved per record against its own start date, because an
        // enrolment has a date range and a March absence is governed by March's scheme.
        SicknessRuleSet governing = await rules.ForAsync(
            [.. records.Select(record => record.EmployeeId).Distinct()], cancellationToken);

        int longTermDays = await LongTermDaysAsync(cancellationToken);

        return [.. records.Select(record =>
        {
            Person? person = people.GetValueOrDefault(record.EmployeeId);
            int spell = Absences.SpellLength(record, today);

            return new SicknessRecordDto
            {
                Id = record.Id,
                EmployeeId = record.EmployeeId,
                EmployeeName = person?.Name ?? "Unknown",
                DepartmentName = person?.DepartmentName,
                ManagerId = person?.ManagerId,
                Kind = record.Kind,
                StartDate = record.StartDate,
                StartPortion = record.StartPortion,
                LeftWorkAt = record.LeftWorkAt,
                EndDate = record.EndDate,
                EndPortion = record.EndPortion,
                OvernightShift = record.OvernightShift,
                ExpectedReturnDate = record.ExpectedReturnDate,

                // Withheld rather than softened. A redacted category that
                // looks like a recorded one would be counted by a report.
                Reason = canViewMedical ? record.Reason : null,

                // Not on this read, whatever the caller holds — except on their own
                // absences and on the echo of a write they just made, where there is
                // nobody to account to. Everybody else asks MedicalDetailAsync, which
                // writes a row saying they did.
                ReasonDetail = includeReasonDetail ? record.ReasonDetail : null,
                MedicalDetailWithheld = !canViewMedical,
                HasReasonDetail = !string.IsNullOrWhiteSpace(record.ReasonDetail),

                Hospitalised = record.Hospitalised,
                NotifiedAt = record.NotifiedAt,
                Source = record.Source,
                ReportedByName = record.ReportedByName,
                ReportedAt = record.ReportedAt,
                ApprovalStatus = record.ApprovalStatus,
                AbsenceState = record.AbsenceState,
                FitNoteStatus = FitNotes.StatusOf(
                    record,
                    today,
                    governing.On(record.EmployeeId, record.StartDate).SelfCertDays),
                Documents =
                [
                    .. record.Documents.Select(document => new SicknessDocumentDto
                    {
                        Id = document.Id,
                        Kind = document.Kind,
                        Name = document.Name,
                        FileId = document.FileId,
                        ValidFrom = document.ValidFrom,
                        ValidTo = document.ValidTo,
                        UploadedAt = document.UploadedAt,
                    }),
                ],
                SpellDays = spell,
                WorkingDaysLost = Round(Absences.WorkingDaysLost(
                    record, today, Pattern(patterns, record.EmployeeId), holidays)),
                LongTerm = Absences.IsLongTerm(record, today, longTermDays),
                ExclusionCategory = record.ExclusionCategory,
                ExclusionReason = record.ExclusionReason,
                ReturnToWork = new ReturnToWorkDto
                {
                    Status = record.RtwStatus,
                    ReturnDate = record.RtwReturnDate,
                    LastSickDay = record.RtwLastSickDay,
                    InterviewRequired = record.RtwInterviewRequired,
                    InterviewHeld = record.RtwInterviewHeld,
                    InterviewDate = record.RtwInterviewDate,
                    InterviewerEmployeeId = record.RtwInterviewerEmployeeId,
                    InterviewerName = NameOf(people, record.RtwInterviewerEmployeeId),
                    SafeToReturn = record.RtwSafeToReturn,
                    Notes = record.RtwNotes,
                    AdjustmentsRecommended = record.RtwAdjustmentsRecommended,
                    OhReferralRecommended = record.RtwOhReferralRecommended,
                    CompletedAt = record.RtwCompletedAt,

                    // Owed, and owed for longer than the grace period. Derived
                    // from the date rather than set by a sweep, so it is true
                    // the moment it becomes true.
                    Overdue = record.RtwStatus == RtwStatus.Pending
                        && (record.RtwReturnDate ?? record.EndDate) is DateOnly back
                        && today.DayNumber - back.DayNumber > ReturnToWorkGraceDays,
                },
                UpdatedAt = record.UpdatedAt,
            };
        })];
    }

    private static decimal Round(decimal value) =>
        Math.Round(value, 1, MidpointRounding.AwayFromZero);

    private static IReadOnlySet<DayOfWeek> Pattern(
        IReadOnlyDictionary<Guid, IReadOnlySet<DayOfWeek>> patterns,
        Guid employeeId) =>
        patterns.TryGetValue(employeeId, out IReadOnlySet<DayOfWeek>? own)
            ? own
            : patterns.GetValueOrDefault(Guid.Empty, new HashSet<DayOfWeek>(WeekdayFallback));

    private static string? NameOf(IReadOnlyDictionary<Guid, Person> people, Guid? id) =>
        id is Guid key && people.TryGetValue(key, out Person? person) ? person.Name : null;

    private async Task<IReadOnlyDictionary<Guid, Person>> PeopleAsync(
        CancellationToken cancellationToken)
    {
        if (_people is not null)
        {
            return _people;
        }

        List<Person> rows = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Status != EmployeeStatus.Deleted)
            .Select(employee => new Person(
                employee.Id,
                employee.FirstName + " " + employee.LastName,
                employee.DepartmentId,
                null,
                employee.ManagerId,
                employee.WorkScheduleId))
            .ToListAsync(cancellationToken);

        Dictionary<Guid, string> departments = await dbContext.Departments
            .AsNoTracking()
            .ToDictionaryAsync(
                department => department.Id, department => department.Name, cancellationToken);

        _people = rows
            .Select(person => person with
            {
                DepartmentName = person.DepartmentId is Guid id
                    ? departments.GetValueOrDefault(id)
                    : null,
            })
            .ToDictionary(person => person.Id);

        return _people;
    }

    // Which days each person works. Keyed by employee, with the tenant default
    // under Guid.Empty so somebody with no schedule of their own still gets
    // the company's week rather than a hardcoded Monday-to-Friday.
    private async Task<IReadOnlyDictionary<Guid, IReadOnlySet<DayOfWeek>>> PatternsAsync(
        CancellationToken cancellationToken)
    {
        if (_patterns is not null)
        {
            return _patterns;
        }

        List<WorkSchedule> schedules = await dbContext.WorkSchedules
            .AsNoTracking()
            .Where(schedule => schedule.IsActive)
            .ToListAsync(cancellationToken);

        Dictionary<Guid, IReadOnlySet<DayOfWeek>> byScheduleId = schedules.ToDictionary(
            schedule => schedule.Id,
            schedule => (IReadOnlySet<DayOfWeek>)schedule.Days.Keys.ToHashSet());

        WorkSchedule? fallback = schedules.Find(schedule => schedule.IsDefault);

        Dictionary<Guid, IReadOnlySet<DayOfWeek>> patterns = new()
        {
            [Guid.Empty] = fallback is null
                ? new HashSet<DayOfWeek>(WeekdayFallback)
                : byScheduleId[fallback.Id],
        };

        foreach (Person person in (await PeopleAsync(cancellationToken)).Values)
        {
            if (person.WorkScheduleId is Guid scheduleId
                && byScheduleId.TryGetValue(scheduleId, out IReadOnlySet<DayOfWeek>? own))
            {
                patterns[person.Id] = own;
            }
        }

        _patterns = patterns;

        return _patterns;
    }

    // Only the days the company actually closes. An observance that is marked and still
    // worked is a working day, and counting it as a closure would shorten every absence
    // spanning it.
    //
    // Department exemptions are deliberately not applied here, unlike the leave day
    // count. This set is cached once for the whole request and read while scoring every
    // employee in the tenant; making it department-aware would mean a set per department
    // to shift a Bradford factor by one day. The leave path is where the exemption
    // changes what somebody is charged, and that is where it is honoured.
    private async Task<IReadOnlySet<DateOnly>> HolidaysAsync(CancellationToken cancellationToken)
    {
        _holidays ??=
        [
            .. await dbContext.PublicHolidays
                .AsNoTracking()
                .Where(holiday => holiday.IsNonWorking)
                .Select(holiday => holiday.Date)
                .ToListAsync(cancellationToken),
        ];

        return _holidays;
    }

    private static int WorkingDaysBetween(
        DateOnly from,
        DateOnly to,
        IReadOnlySet<DateOnly> holidays)
    {
        int days = 0;

        for (DateOnly day = from; day <= to; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
                && !holidays.Contains(day))
            {
                days++;
            }
        }

        return days;
    }

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken) =>
        TenantClock.DayOf(timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

    private async Task<string?> ZoneAsync(CancellationToken cancellationToken)
    {
        if (_zone is not null)
        {
            return _zone;
        }

        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        _zone = settings?.TimeZoneId;

        return _zone;
    }

    private sealed record Person(
        Guid Id,
        string Name,
        Guid? DepartmentId,
        string? DepartmentName,
        Guid? ManagerId,
        Guid? WorkScheduleId);
}
