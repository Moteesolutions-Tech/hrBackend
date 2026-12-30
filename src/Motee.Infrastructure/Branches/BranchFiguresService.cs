using Microsoft.EntityFrameworkCore;
using Motee.Application.Branches;
using Motee.Application.Tenancy;
using Motee.Domain.Attendance;
using Motee.Domain.Authorization;
using Motee.Domain.Branches;
using Motee.Domain.Common;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Helpdesk;
using Motee.Domain.Learning;
using Motee.Domain.Leave;
using Motee.Domain.Relations;
using Motee.Domain.Tenants;
using Motee.Domain.Work;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Branches;

// Loads the records the ten indicators are derived from, and hands them to the engine.
//
// All the arithmetic is in Motee.Domain.Branches.BranchFigures, where it can be read and
// tested without a database. This class does two things only: it decides which records
// are in scope, and it turns the attendance table into one row per scheduled day —
// which it has to, because that table only holds a row where somebody punched, and an
// absence is the absence of a row.
//
// Loaded once for the widest span the request covers rather than once per period. A
// twelve-week trend is thirteen periods over ninety-one days of overlapping records, and
// reloading per period would be thirteen passes over the same rows.
internal sealed class BranchFiguresService(
    MoteeDbContext dbContext,
    EmployeeReach reach,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider,
    IBranchPerformanceService performance) : IBranchFiguresService
{
    public async Task<BranchFiguresResult> FiguresAsync(
        BranchFiguresRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (request.Ranges.Count == 0)
        {
            return BranchFiguresResult.Failed(BranchFigureRefusal.NoRanges);
        }

        if (request.Ranges.Count > BranchFigureLimits.MostRanges)
        {
            return BranchFiguresResult.Failed(BranchFigureRefusal.TooManyRanges);
        }

        List<FigureRange> ranges = [];

        foreach (FigureRangeRequest wanted in request.Ranges)
        {
            if (wanted.End < wanted.Start)
            {
                return BranchFiguresResult.Failed(BranchFigureRefusal.RangeEndsBeforeItStarts);
            }

            FigureRange range = new() { Start = wanted.Start, End = wanted.End };

            if (range.Days > BranchFigureLimits.LongestRangeDays)
            {
                return BranchFiguresResult.Failed(BranchFigureRefusal.RangeTooLong);
            }

            ranges.Add(range);
        }

        // The branches in play, and whether the caller may see the ones they named. A
        // caller asking for a branch outside their reach is told it is unknown rather
        // than handed an empty row, which would read as "that branch has no records".
        IReadOnlyList<Guid> reachable = await ReachableAsync(viewer, cancellationToken);

        List<Guid> branchIds = request.BranchIds.Count == 0
            ? [.. reachable]
            : [.. request.BranchIds.Distinct()];

        if (branchIds.Except(reachable).Any())
        {
            return BranchFiguresResult.Failed(BranchFigureRefusal.UnknownBranch);
        }

        DateOnly from = ranges.Min(range => range.Start);
        DateOnly to = ranges.Max(range => range.End);

        BranchFigureInput input = await LoadAsync(viewer, branchIds, from, to, cancellationToken);

        BranchPerformanceSettingsDto settings =
            await performance.SettingsAsync(cancellationToken);

        Dictionary<Guid, string> names = await dbContext.Branches
            .AsNoTracking()
            .Where(branch => branchIds.Contains(branch.Id))
            .ToDictionaryAsync(branch => branch.Id, branch => branch.Name, cancellationToken);

        List<BranchKpi> scoreKpis = settings.ScoreKpis.Count == 0
            ? [.. BranchFigures.DefaultScoreKpis]
            : [.. settings.ScoreKpis];

        List<BranchFigurePeriodDto> periods = [];

        foreach (FigureRange range in ranges)
        {
            List<BranchFigureRowDto> rows =
            [
                .. branchIds.Select(branchId => Row(
                    input,
                    branchId,
                    names.GetValueOrDefault(branchId),
                    range,
                    null,
                    scoreKpis)),
            ];

            periods.Add(new BranchFigurePeriodDto
            {
                Start = range.Start,
                End = range.End,
                Branches = rows,
                Together = Row(input, null, null, range, branchIds, scoreKpis),
            });
        }

        return BranchFiguresResult.Ok(new BranchFiguresDto
        {
            Ranges = periods,
            Targets = settings.Targets,
            ScoreKpis = scoreKpis,
        });
    }

    public async Task<OutstandingActionsResult> OutstandingAsync(
        Guid branchId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<Guid> reachable = await ReachableAsync(viewer, cancellationToken);

        if (!reachable.Contains(branchId))
        {
            return OutstandingActionsResult.Failed(BranchFigureRefusal.UnknownBranch);
        }

        Dictionary<Guid, string> people = await reach.Of(viewer)
            .AsNoTracking()
            .Where(employee => employee.BranchId == branchId
                && EmployeeLifecycle.InPost.Contains(employee.Status))
            .ToDictionaryAsync(
                employee => employee.Id,
                employee => employee.FirstName + " " + employee.LastName,
                cancellationToken);

        if (people.Count == 0)
        {
            return OutstandingActionsResult.Ok([]);
        }

        List<Guid> ids = [.. people.Keys];
        string? zone = await ZoneAsync(cancellationToken);
        DateOnly today = TenantClock.DayOf(timeProvider.GetUtcNow(), zone);

        List<OutstandingActionDto> actions = [];

        actions.AddRange((await dbContext.TaskItems
            .AsNoTracking()

            // Rows somebody wrote, not rows mirrored from somewhere else. A workforce
            // risk action plan puts a copy of each step on its holder's list, and the
            // register already reports those under the risk they belong to — with the
            // verifier and the history this list cannot show. Counting the copy here
            // would report the same outstanding work twice, in two places, only one of
            // which can be acted on.
            .Where(task => task.SourceKind == TaskSourceKind.Manual)
            .Where(task => ids.Contains(task.AssigneeEmployeeId)
                && task.CompletedOn == null
                && task.DueOn != null
                && task.DueOn < today)
            .Select(task => new { task.Title, task.AssigneeEmployeeId, task.DueOn })
            .ToListAsync(cancellationToken))
            .Select(task => new OutstandingActionDto
            {
                Kind = OutstandingActionKind.OverdueTask,
                Title = task.Title,
                Owner = people[task.AssigneeEmployeeId],
                Date = task.DueOn,
            }));

        actions.AddRange((await dbContext.HelpdeskTickets
            .AsNoTracking()
            .Where(ticket => ids.Contains(ticket.SubmitterEmployeeId)
                && ticket.Status != TicketStatus.Resolved
                && ticket.Status != TicketStatus.Closed)
            .Select(ticket => new
            {
                ticket.Subject,
                ticket.SubmitterEmployeeId,
                ticket.CreatedAt,
            })
            .ToListAsync(cancellationToken))
            .Select(ticket => new OutstandingActionDto
            {
                Kind = OutstandingActionKind.OpenTicket,
                Title = ticket.Subject,
                Owner = people[ticket.SubmitterEmployeeId],
                Date = TenantClock.DayOf(ticket.CreatedAt, zone),
            }));

        // Counted, never named. The branch is told a case is open and nothing else —
        // the complainant's name reaching the person they may be complaining about is
        // the one harm this endpoint is in a position to do. The frontend's own engine
        // takes the same line, and the description is deliberately not read either.
        actions.AddRange((await dbContext.ErCases
            .AsNoTracking()
            .Where(record => record.RaisedByEmployeeId != null
                && ids.Contains(record.RaisedByEmployeeId.Value)
                && record.ComplaintType == CaseComplaintType.Grievance
                && record.Stage != CaseStage.Closed)
            .Select(record => record.RaisedOn)
            .ToListAsync(cancellationToken))
            .Select(raisedOn => new OutstandingActionDto
            {
                Kind = OutstandingActionKind.OpenGrievance,
                Title = "Open grievance case",
                Owner = "HR (confidential)",
                Date = raisedOn,
            }));

        // Training that was assigned a deadline and has not been met. A failed attempt
        // still counts — it has to be retaken, and the mandatory-training engine reads it
        // the same way — but somebody taken off a course does not, because the assignment
        // was withdrawn rather than missed.
        actions.AddRange((await dbContext.CourseEnrollments
            .AsNoTracking()
            .Where(enrollment => ids.Contains(enrollment.EmployeeId)
                && enrollment.DueOn != null
                && enrollment.DueOn < today
                && enrollment.Status != EnrollmentStatus.Completed
                && enrollment.Status != EnrollmentStatus.Dropped)
            .Join(
                dbContext.Courses.AsNoTracking(),
                enrollment => enrollment.CourseId,
                course => course.Id,
                (enrollment, course) => new
                {
                    enrollment.EmployeeId,
                    enrollment.DueOn,
                    course.Title,
                })
            .ToListAsync(cancellationToken))
            .Select(enrollment => new OutstandingActionDto
            {
                Kind = OutstandingActionKind.Training,
                Title = $"{enrollment.Title} — overdue",
                Owner = people[enrollment.EmployeeId],
                Date = enrollment.DueOn,
            }));

        actions.AddRange((await dbContext.DocumentShares
            .AsNoTracking()
            .Where(share => ids.Contains(share.EmployeeId))
            .Join(
                dbContext.HrDocuments.AsNoTracking().Where(document => !document.IsArchived
                    && document.TrashedAt == null
                    && (document.ReviewStatus == DocumentReviewStatus.Rejected
                        || (document.ExpiryDate != null && document.ExpiryDate < today))),
                share => share.DocumentId,
                document => document.Id,
                (share, document) => new
                {
                    share.EmployeeId,
                    document.Name,
                    document.ReviewStatus,
                    document.ExpiryDate,
                })
            .ToListAsync(cancellationToken))
            .Select(document => new OutstandingActionDto
            {
                Kind = OutstandingActionKind.Document,
                Title = document.ExpiryDate != null && document.ExpiryDate < today
                    ? $"{document.Name} — expired"
                    : $"{document.Name} — rejected",
                Owner = people[document.EmployeeId],
                Date = document.ExpiryDate,
            }));

        // Oldest first, so the worst arrears read first. A null date sorts last: there is
        // nothing to be late against.
        return OutstandingActionsResult.Ok(
        [
            .. actions
                .OrderBy(action => action.Date ?? DateOnly.MaxValue)
                .ThenBy(action => action.Kind)
                .ThenBy(action => action.Title, StringComparer.Ordinal),
        ]);
    }

    private static BranchFigureRowDto Row(
        BranchFigureInput input,
        Guid? branchId,
        string? name,
        FigureRange range,
        IReadOnlyCollection<Guid>? scope,
        IReadOnlyCollection<BranchKpi> scoreKpis)
    {
        IReadOnlyDictionary<BranchKpi, decimal?> values =
            BranchFigures.Compute(input, branchId, range, scope);

        return new BranchFigureRowDto
        {
            BranchId = branchId,
            BranchName = name,
            Headcount = BranchFigures.Posted(input, branchId, scope),
            TasksCompleted = BranchFigures.Completed(input, branchId, range, scope),
            Values = values,
            Score = BranchFigures.Score(values, scoreKpis),
        };
    }

    // Which branches this caller may be told about.
    //
    // A branch-scoped level names its sites outright. Anybody else is judged by the
    // people they reach, which is the same rule every other register uses — a
    // department-scoped HR user sees the branches their people are posted to and no
    // others.
    public async Task<IReadOnlyList<Guid>> ReachableAsync(
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (viewer.ReachesEveryone)
        {
            return await dbContext.Branches
                .AsNoTracking()
                .Select(branch => branch.Id)
                .ToListAsync(cancellationToken);
        }

        if (viewer.Scope.Kind == DataScopeKind.Branch)
        {
            return await dbContext.Branches
                .AsNoTracking()
                .Where(branch => viewer.Scope.BranchIds.Contains(branch.Id))
                .Select(branch => branch.Id)
                .ToListAsync(cancellationToken);
        }

        return await reach.Of(viewer)
            .AsNoTracking()
            .Where(employee => employee.BranchId != null)
            .Select(employee => employee.BranchId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    private async Task<BranchFigureInput> LoadAsync(
        Viewer viewer,
        IReadOnlyList<Guid> branchIds,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        // People in post at the named sites. Leavers are out: a branch is not
        // understaffed because somebody left in March, and their old overdue tasks are
        // not a thing anybody there can clear.
        List<FigurePerson> people = await reach.Of(viewer)
            .AsNoTracking()
            .Where(employee => employee.BranchId != null
                && branchIds.Contains(employee.BranchId.Value)
                && EmployeeLifecycle.InPost.Contains(employee.Status))
            .Select(employee => new FigurePerson
            {
                Id = employee.Id,
                BranchId = employee.BranchId,
            })
            .ToListAsync(cancellationToken);

        List<Guid> ids = [.. people.Select(person => person.Id)];

        // The company's own clock. A punch at half past nine in Lagos is half past nine
        // there, and judging it against London's would mark a whole branch late.
        string? zone = await ZoneAsync(cancellationToken);

        // A coarse upper bound for the instant-keyed tables, a day wide of the widest
        // period end so that no timezone can push a record out of range. The precise
        // comparison happens on the company day the engine is given.
        DateTimeOffset ceiling = new(
            to.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        // Posted is counted off the whole register rather than through the caller's
        // reach, which the nine rate indicators do use. Staffing is a fact about the
        // site: a department-scoped manager reaching three of ten people at a full
        // branch must not be told it is thirty per cent staffed. That was B25.
        List<FigureBranch> branches = await dbContext.Branches
            .AsNoTracking()
            .Where(branch => branchIds.Contains(branch.Id))
            .Select(branch => new FigureBranch
            {
                Id = branch.Id,
                HeadcountTarget = branch.HeadcountTarget,
                Posted = dbContext.Employees.Count(employee =>
                    employee.BranchId == branch.Id
                    && EmployeeLifecycle.InPost.Contains(employee.Status)),
            })
            .ToListAsync(cancellationToken);

        if (ids.Count == 0)
        {
            return Empty(people, branches);
        }

        // Tasks, tickets, grievances and reviews are stocks read as at a period's end,
        // so they are bounded above by the widest end and not below by the earliest
        // start: a task raised two years ago and never done is still overdue today.
        List<FigureTask> tasks = await dbContext.TaskItems
            .AsNoTracking()

            // Mirrored rows left out, and this one is not a reporting nicety but a loop
            // that would otherwise feed itself. Task completion and overdue tasks are two
            // of the indicators the risk rules read: a plan raised to clear a backlog
            // would itself be counted as unfinished work at that branch, so responding to
            // "overdue work is building up" would make the figure that raised it worse,
            // and every plan of any kind would drag task completion down far enough to
            // invent a "below target" risk out of the act of dealing with the first one.
            .Where(task => task.SourceKind == TaskSourceKind.Manual)
            .Where(task => ids.Contains(task.AssigneeEmployeeId) && task.DueOn != null)
            .Select(task => new FigureTask
            {
                AssigneeId = task.AssigneeEmployeeId,
                DueOn = task.DueOn,
                CompletedOn = task.CompletedOn,
            })
            .ToListAsync(cancellationToken);

        List<FigureEnrolment> enrolments = await dbContext.CourseEnrollments
            .AsNoTracking()
            .Where(enrolment => ids.Contains(enrolment.EmployeeId) && enrolment.EnrolledOn <= to)
            .Select(enrolment => new FigureEnrolment
            {
                EmployeeId = enrolment.EmployeeId,
                Status = enrolment.Status,
                EnrolledOn = enrolment.EnrolledOn,
                CompletedOn = enrolment.CompletedOn,
            })
            .ToListAsync(cancellationToken);

        List<FigureSickness> sickness = await dbContext.SicknessRecords
            .AsNoTracking()
            .Where(record => ids.Contains(record.EmployeeId)
                && record.StartDate <= to
                && (record.EndDate == null || record.EndDate >= from))
            .Select(record => new FigureSickness
            {
                EmployeeId = record.EmployeeId,
                Start = record.StartDate,
                End = record.EndDate,
            })
            .ToListAsync(cancellationToken);

        // Read as instants and turned into company days here rather than in SQL. The
        // database cannot apply the tenant's timezone, and a ticket raised at half past
        // eleven at night in Lagos belongs to the day it was there — filing it under
        // tomorrow would move it across a period boundary.
        List<FigureTicket> tickets =
        [
            .. (await dbContext.HelpdeskTickets
                .AsNoTracking()
                .Where(ticket => ids.Contains(ticket.SubmitterEmployeeId)
                    && ticket.CreatedAt < ceiling)
                .Select(ticket => new
                {
                    ticket.SubmitterEmployeeId,
                    ticket.Status,
                    ticket.CreatedAt,
                    ticket.ResolvedAt,
                })
                .ToListAsync(cancellationToken))
                .Select(ticket => new FigureTicket
                {
                    EmployeeId = ticket.SubmitterEmployeeId,

                    // Anything not finished. Wider than the frontend's
                    // open-or-in-progress: a ticket parked on a third party is still an
                    // outstanding issue for the branch, and calling it closed because
                    // nobody there can act on it is how a backlog vanishes from a report.
                    IsOpen = ticket.Status is not TicketStatus.Resolved
                        and not TicketStatus.Closed,
                    OpenedOn = TenantClock.DayOf(ticket.CreatedAt, zone),
                    ResolvedOn = ticket.ResolvedAt is DateTimeOffset resolved
                        ? TenantClock.DayOf(resolved, zone)
                        : null,
                }),
        ];

        // Grievances only, not the whole case register. A disciplinary is a case about
        // somebody rather than an issue they raised, and counting it here would mark a
        // branch down for enforcing its own standards.
        List<FigureGrievance> grievances = await dbContext.ErCases
            .AsNoTracking()
            .Where(record => record.RaisedByEmployeeId != null
                && ids.Contains(record.RaisedByEmployeeId.Value)
                && record.ComplaintType == CaseComplaintType.Grievance
                && record.RaisedOn <= to)
            .Select(record => new FigureGrievance
            {
                EmployeeId = record.RaisedByEmployeeId!.Value,
                IsOpen = record.Stage != CaseStage.Closed,
                RaisedOn = record.RaisedOn,
            })
            .ToListAsync(cancellationToken);

        List<FigureReview> reviews =
        [
            .. (await dbContext.PerformanceReviews
                .AsNoTracking()
                .Where(review => ids.Contains(review.EmployeeId)
                    && review.CompletedAt != null
                    && review.CompletedAt < ceiling)
                .Select(review => new
                {
                    review.EmployeeId,
                    review.CalibratedRating,
                    review.ManagerRating,
                    review.CompletedAt,
                })
                .ToListAsync(cancellationToken))
                .Select(review => new FigureReview
                {
                    EmployeeId = review.EmployeeId,
                    Rating = review.CalibratedRating ?? review.ManagerRating,
                    CompletedOn = TenantClock.DayOf(review.CompletedAt!.Value, zone),
                }),
        ];

        return new BranchFigureInput
        {
            People = people,
            Branches = branches,
            Tasks = tasks,
            Days = await DaysAsync(ids, from, to, zone, cancellationToken),
            Enrolments = enrolments,
            Documents = await DocumentsAsync(ids, cancellationToken),
            Sickness = sickness,
            Tickets = tickets,
            Grievances = grievances,
            Reviews = reviews,
        };
    }

    // What is on each person's file and whether it is in order.
    //
    // Two sources summed into one list, as the frontend does: documents shared onto an
    // employee's file, and background checks. The product has no per-employee document
    // status of its own — a document's review status lives on the library row — so an
    // accepted, unexpired share is the nearest thing to "verified and in date".
    private async Task<IReadOnlyList<FigureDocument>> DocumentsAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken)
    {
        List<FigureDocument> documents = await dbContext.DocumentShares
            .AsNoTracking()
            .Where(share => ids.Contains(share.EmployeeId))
            .Join(
                dbContext.HrDocuments.AsNoTracking().Where(document => !document.IsArchived
                    && document.TrashedAt == null),
                share => share.DocumentId,
                document => document.Id,
                (share, document) => new FigureDocument
                {
                    EmployeeId = share.EmployeeId,
                    IsAccepted = document.ReviewStatus == DocumentReviewStatus.Accepted,
                    ExpiresOn = document.ExpiryDate,
                })
            .ToListAsync(cancellationToken);

        List<FigureDocument> checks = await dbContext.EmployeeBackgroundChecks
            .AsNoTracking()
            .Where(check => ids.Contains(check.EmployeeId))
            .Select(check => new FigureDocument
            {
                EmployeeId = check.EmployeeId,

                // Every kind, not only DBS. A Nigerian company runs police reports and
                // holds no DBS at all, and an indicator that reads nothing for half the
                // product's countries is not an indicator.
                IsAccepted = check.Status == BackgroundCheckStatus.Cleared,
                ExpiresOn = check.ExpiresOn,
            })
            .ToListAsync(cancellationToken);

        return [.. documents, .. checks];
    }

    // One row per day each person was due to work, carrying the status that day amounted
    // to — the same derivation the attendance screen shows, because a figure that
    // disagrees with the screen it came from is a figure nobody trusts.
    //
    // The table holds a row only where somebody punched. Without the empty days an
    // absence is invisible and every branch reports full attendance for ever, which is
    // precisely the bug this synthesis exists to prevent.
    private async Task<IReadOnlyList<FigureDay>> DaysAsync(
        IReadOnlyList<Guid> ids,
        DateOnly from,
        DateOnly to,
        string? zone,
        CancellationToken cancellationToken)
    {
        Dictionary<(Guid Person, DateOnly Day), AttendanceRecord> punched =
            await dbContext.AttendanceRecords
                .AsNoTracking()
                .Where(record => ids.Contains(record.EmployeeId)
                    && record.Date >= from
                    && record.Date <= to)
                .ToDictionaryAsync(
                    record => (record.EmployeeId, record.Date),
                    record => record,
                    cancellationToken);

        List<LeaveSpan> leave = await dbContext.LeaveRequests
            .AsNoTracking()
            .Where(request => ids.Contains(request.EmployeeId)
                && request.Status == LeaveRequestStatus.Approved
                && request.StartDate <= to
                && request.EndDate >= from)
            .Select(request => new LeaveSpan
            {
                EmployeeId = request.EmployeeId,
                Start = request.StartDate,
                End = request.EndDate,
            })
            .ToListAsync(cancellationToken);

        // Resolved from two queries rather than one call per employee. The schedule
        // service answers for one person at a time, which is right for a screen showing
        // one person and is five hundred round trips here.
        Dictionary<Guid, Guid?> assigned = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => ids.Contains(employee.Id))
            .ToDictionaryAsync(
                employee => employee.Id,
                employee => employee.WorkScheduleId,
                cancellationToken);

        List<WorkSchedule> schedules = await dbContext.WorkSchedules
            .AsNoTracking()
            .Where(schedule => schedule.IsActive)
            .ToListAsync(cancellationToken);

        Dictionary<Guid, WorkSchedule> byId = schedules.ToDictionary(schedule => schedule.Id);
        WorkSchedule? fallback = schedules.Find(schedule => schedule.IsDefault);

        List<FigureDay> days = [];

        foreach (Guid id in ids)
        {
            WorkSchedule? schedule = assigned.GetValueOrDefault(id) is Guid scheduleId
                ? byId.GetValueOrDefault(scheduleId) ?? fallback
                : fallback;

            // No schedule at all means no day can be judged. A company without one
            // cannot have an attendance rate, which is better than inventing a working
            // week and reporting everybody absent on days they never owed.
            if (schedule is null)
            {
                continue;
            }

            for (DateOnly day = from; day <= to; day = day.AddDays(1))
            {
                if (!schedule.Days.ContainsKey(day.DayOfWeek))
                {
                    continue;
                }

                bool onLeave = leave.Any(span => span.EmployeeId == id
                    && span.Start <= day
                    && span.End >= day);

                punched.TryGetValue((id, day), out AttendanceRecord? record);

                days.Add(new FigureDay
                {
                    EmployeeId = id,
                    Date = day,
                    Status = AttendanceDay.Status(
                        schedule,
                        day.DayOfWeek,
                        onLeave,
                        At(record?.ClockInAt, zone),
                        At(record?.ClockOutAt, zone),

                        // Every day but the last is over. The widest end is the caller's
                        // own reference day, so the open day is the one it names.
                        dayIsOver: day < to),
                });
            }
        }

        return days;
    }

    private static TimeOnly? At(DateTimeOffset? instant, string? zone) =>
        instant is DateTimeOffset moment ? TenantClock.TimeOf(moment, zone) : null;

    private async Task<string?> ZoneAsync(CancellationToken cancellationToken)
    {
        // Scoped by id. Tenants are not themselves tenant-scoped, so the global filter
        // does not touch this table and an unfiltered read returns some arbitrary
        // company's row — which on a real server judges Lagos by London's clock.
        //
        // And the whole Settings object, not a field of it: it is jsonb behind a value
        // converter, so selecting a property of it does not reach the column.
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return settings?.TimeZoneId;
    }

    private static BranchFigureInput Empty(
        IReadOnlyList<FigurePerson> people,
        IReadOnlyList<FigureBranch> branches) => new()
        {
            People = people,
            Branches = branches,
            Tasks = [],
            Days = [],
            Enrolments = [],
            Documents = [],
            Sickness = [],
            Tickets = [],
            Grievances = [],
            Reviews = [],
        };

    private sealed record LeaveSpan
    {
        public required Guid EmployeeId { get; init; }

        public required DateOnly Start { get; init; }

        public required DateOnly End { get; init; }
    }
}
