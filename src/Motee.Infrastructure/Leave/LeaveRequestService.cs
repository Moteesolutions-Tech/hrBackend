using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Application.Leave;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Leave;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Leave;

internal sealed class LeaveRequestService(
    MoteeDbContext dbContext,
    IApprovalService approvals,
    ILeaveBalanceService balances,
    LeaveYearResolver leaveYears,
    LeaveSchemeResolver schemes,
    Common.TenantDay tenantDay,
    HolidayLookup holidays,
    LeaveNotices notices,
    LeaveWarnings warnings,
    IRequestContext requestContext,
    ICurrentEmployee currentEmployee,
    Authorization.EmployeeReach reach,
    TimeProvider timeProvider) : ILeaveRequestService
{
    public async Task<PagedResult<LeaveRequestDto>> ListAsync(
        LeaveRequestQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        IQueryable<LeaveRequest> matching = Narrow(Filter(query), viewer);

        int total = await matching.CountAsync(cancellationToken);

        List<LeaveRequestDto> items = await Project(matching)
            .OrderByDescending(request => request.StartDate)
            .ThenBy(request => request.EmployeeName)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<LeaveRequestDto>
        {
            Items = await WithWarningsAsync(
                await WithApprovalsAsync(items, cancellationToken), viewer, cancellationToken),
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<LeaveRequestDto?> GetAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // Narrowed in the same query rather than checked after: this one projects
        // straight to the DTO, so there is no entity in hand to test. Out of reach
        // comes back as nothing, which the endpoint answers as not found — and a leave
        // reason is often medical, so this is the one that mattered most.
        List<LeaveRequestDto> found = await Project(
                Narrow(dbContext.LeaveRequests.Where(request => request.Id == id), viewer))
            .Take(1)
            .ToListAsync(cancellationToken);

        return (await WithWarningsAsync(
                await WithApprovalsAsync(found, cancellationToken), viewer, cancellationToken))
            .FirstOrDefault();
    }

    public async Task<LeaveRequestResult> SubmitAsync(
        LeaveRequestSubmission request,
        CancellationToken cancellationToken = default)
    {
        Validation check = await ValidateAsync(
            new LeaveQuoteRequest
            {
                EmployeeId = request.EmployeeId,
                LeaveTypeId = request.LeaveTypeId,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                IsHalfDay = request.IsHalfDay,
            },
            cancellationToken);

        if (check.Problems.Count > 0)
        {
            return LeaveRequestResult.Failed(check.Problems[0], check.Message);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        LeaveRequest booking = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = request.EmployeeId,
            LeaveTypeId = request.LeaveTypeId,
            StartDate = request.StartDate,
            EndDate = request.EndDate,
            IsHalfDay = request.IsHalfDay,
            HalfDayPeriod = request.IsHalfDay ? Trimmed(request.HalfDayPeriod) : null,

            // Snapshotted, not recomputed on read: a public holiday added later would
            // otherwise silently change what somebody's past leave cost them.
            TotalDays = check.TotalDays,
            LeaveYearStart = check.Year.Start,
            Status = LeaveRequestStatus.Pending,
            Reason = Trimmed(request.Reason),
            Notes = Trimmed(request.Notes),
            ReliefEmployeeId = request.ReliefEmployeeId,
            ContactPhone = Trimmed(request.ContactPhone),
            ContactAddress = Trimmed(request.ContactAddress),
            SubmittedByUserId = CurrentUser(),
            SubmittedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.LeaveRequests.Add(booking);
        await dbContext.SaveChangesAsync(cancellationToken);

        ApprovalResult chain = await approvals.StartAsync(
            new StartApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                SubjectType = LeaveSubject.Type,
                SubjectId = booking.Id,
                SubjectEmployeeId = request.EmployeeId,

                // What the register shows instead of a bare document type. The leave
                // type's name rather than "Leave request", because "Compassionate
                // leave" and "Annual leave" are decided differently.
                Title = await LeaveTypeNameAsync(request.LeaveTypeId, cancellationToken),
                Summary = Describe(booking),
                FileIds = request.FileIds,
                SignatureFileId = request.SignatureFileId,
            },
            cancellationToken);

        // Whether this method is the one that decided the booking, rather than the chain.
        // Only that case needs the decision notice raised from here: a chain that settled
        // at submission has already told the observer, which raised it.
        bool approvedWithoutAChain = false;

        if (chain.Succeeded)
        {
            booking.ApprovalInstanceId = chain.Approval!.Id;
        }
        else if (chain.Outcome == ApprovalOutcome.TemplateNotFound)
        {
            // No workflow configured for leave. Approved on submission rather than left
            // pending for ever: a company that has not set up a chain is not a company
            // where leave should be impossible, and the alternative is a queue nobody
            // owns filling up silently.
            booking.Status = LeaveRequestStatus.Approved;
            booking.DecidedAt = now;
            approvedWithoutAChain = true;
        }
        else
        {
            // The chain exists but could not run — nobody to ask, or evidence the policy
            // requires was not attached. The booking is withdrawn rather than left
            // half-made, and the reason says which.
            dbContext.LeaveRequests.Remove(booking);
            await dbContext.SaveChangesAsync(cancellationToken);

            return LeaveRequestResult.Failed(
                ApprovalStartFailures.NeedsSignature(chain.Outcome)
                    ? LeaveRequestOutcome.SignatureRequired
                    : LeaveRequestOutcome.NoPolicy,
                chain.Reason ?? "The leave approval workflow could not be started.");
        }

        booking.UpdatedAt = timeProvider.GetUtcNow();
        await dbContext.SaveChangesAsync(cancellationToken);

        await notices.OnRequestedAsync(booking, cancellationToken);

        // A company with no chain configured has its leave approved on submission, in the
        // branch above, and there is no observer to raise the notice because there is no
        // chain. A chain that approved itself at submission — every step optional and
        // nobody to do any of them — goes through the observer instead, so testing the
        // status here rather than which branch set it would send that one twice.
        if (approvedWithoutAChain)
        {
            await notices.OnDecidedAsync(booking, cancellationToken);
        }

        // Reading back the row this call just wrote, so the narrowing has already
        // happened — whoever reached this line was allowed to change it. Narrowing
        // again would mean a manager booking leave for somebody outside their scope
        // got an empty success.
        return LeaveRequestResult.Ok(
            (await GetAsync(booking.Id, Viewer.Everything, cancellationToken))!);
    }

    public async Task<LeaveRequestResult> AmendMineAsync(
        Guid id,
        LeaveRequestAmendment request,
        CancellationToken cancellationToken = default)
    {
        if (await MineAsync(id, cancellationToken) is LeaveRequestOutcome refusal)
        {
            return LeaveRequestResult.Failed(refusal);
        }

        return await AmendAsync(id, request, cancellationToken);
    }

    public async Task<LeaveRequestResult> CancelMineAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (await MineAsync(id, cancellationToken) is LeaveRequestOutcome refusal)
        {
            return LeaveRequestResult.Failed(refusal);
        }

        // Checked here and not in CancelAsync, which HR reaches too. The date rule is
        // about who is cancelling rather than about the booking: an employee handing
        // themselves back a week they have already spent away is the thing being
        // stopped, and HR correcting the same record is ordinary work.
        DateOnly start = await dbContext.LeaveRequests
            .AsNoTracking()
            .Where(request => request.Id == id)
            .Select(request => request.StartDate)
            .FirstOrDefaultAsync(cancellationToken);

        if (start <= await tenantDay.TodayAsync(cancellationToken))
        {
            return LeaveRequestResult.Failed(LeaveRequestOutcome.AlreadyStarted);
        }

        return await CancelAsync(id, reason, cancellationToken);
    }

    // Null when the request is the caller's own, otherwise the refusal to return.
    //
    // Somebody else's reads as not found, like every other narrowed read here: saying
    // "that is not yours" confirms whose it is.
    private async Task<LeaveRequestOutcome?> MineAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return LeaveRequestOutcome.NoEmployeeRecord;
        }

        bool mine = await dbContext.LeaveRequests
            .AsNoTracking()
            .AnyAsync(
                request => request.Id == id && request.EmployeeId == me,
                cancellationToken);

        return mine ? null : LeaveRequestOutcome.NotFound;
    }

    public async Task<LeaveRequestResult> AmendAsync(
        Guid id,
        LeaveRequestAmendment request,
        CancellationToken cancellationToken = default)
    {
        LeaveRequest? booking = await dbContext.LeaveRequests
            .FirstOrDefaultAsync(existing => existing.Id == id, cancellationToken);

        if (booking is null)
        {
            return LeaveRequestResult.Failed(LeaveRequestOutcome.NotFound);
        }

        // Only while it is still waiting. Approved leave changes by being cancelled and
        // rebooked, which leaves a trace that it changed.
        if (booking.Status != LeaveRequestStatus.Pending)
        {
            return LeaveRequestResult.Failed(LeaveRequestOutcome.NotAmendable);
        }

        // The rule that matters. An approver decided on the dates they were shown, and a
        // chain where step one has signed off cannot have its subject rewritten — their
        // approval would then attest to something they never saw.
        //
        // Read off the steps rather than the instance's status: a three-step chain with
        // one approval is still Pending overall, and that is exactly the case to refuse.
        if (booking.ApprovalInstanceId is Guid instance
            && await dbContext.ApprovalStepInstances.AnyAsync(
                step => step.InstanceId == instance && step.DecidedAt != null,
                cancellationToken))
        {
            return LeaveRequestResult.Failed(LeaveRequestOutcome.AlreadyDecided);
        }

        Validation check = await ValidateAsync(
            new LeaveQuoteRequest
            {
                EmployeeId = booking.EmployeeId,
                LeaveTypeId = request.LeaveTypeId,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                IsHalfDay = request.IsHalfDay,

                // Itself. See LeaveQuoteRequest.ExcludeRequestId: a Pending request holds
                // its own days and occupies its own dates.
                ExcludeRequestId = id,
            },
            cancellationToken);

        if (check.Problems.Count > 0)
        {
            return LeaveRequestResult.Failed(check.Problems[0], check.Message);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        booking.LeaveTypeId = request.LeaveTypeId;
        booking.StartDate = request.StartDate;
        booking.EndDate = request.EndDate;
        booking.IsHalfDay = request.IsHalfDay;
        booking.HalfDayPeriod = request.IsHalfDay ? Trimmed(request.HalfDayPeriod) : null;

        // Re-snapshotted, like a submission: the cost is worked out once against the
        // policy and the calendar as they are now, not recomputed on every read.
        booking.TotalDays = check.TotalDays;
        booking.LeaveYearStart = check.Year.Start;

        booking.Reason = Trimmed(request.Reason);
        booking.Notes = Trimmed(request.Notes);
        booking.ReliefEmployeeId = request.ReliefEmployeeId;
        booking.ContactPhone = Trimmed(request.ContactPhone);
        booking.ContactAddress = Trimmed(request.ContactAddress);
        booking.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        // The chain is told what it is now deciding. Nobody has ruled on it — the check
        // above guarantees that — so no approval is being rewritten, and the alternative
        // is a queue describing dates the request no longer has.
        if (booking.ApprovalInstanceId is Guid chain)
        {
            await approvals.RedescribeAsync(
                chain,
                await LeaveTypeNameAsync(request.LeaveTypeId, cancellationToken),
                Describe(booking),
                cancellationToken);
        }

        await notices.OnRequestedAsync(booking, cancellationToken);

        return LeaveRequestResult.Ok(
            (await GetAsync(id, Viewer.Everything, cancellationToken))!);
    }

    public async Task<LeaveRequestResult> CancelAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        LeaveRequest? booking = await dbContext.LeaveRequests
            .FirstOrDefaultAsync(request => request.Id == id, cancellationToken);

        if (booking is null)
        {
            return LeaveRequestResult.Failed(LeaveRequestOutcome.NotFound);
        }

        if (!LeaveRequestLifecycle.CanCancel(booking.Status))
        {
            return LeaveRequestResult.Failed(LeaveRequestOutcome.NotCancellable);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        booking.Status = LeaveRequestStatus.Cancelled;
        booking.CancelledByUserId = CurrentUser();
        booking.CancelledAt = now;
        booking.CancellationReason = Trimmed(reason);
        booking.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        // Withdraw the chain too, so it leaves the approvers' queues. Somebody being
        // asked to decide leave that has already been withdrawn is how a queue stops
        // being worth reading.
        if (booking.ApprovalInstanceId is Guid instanceId)
        {
            await approvals.CancelAsync(instanceId, reason, cancellationToken);
        }

        // As above: a read-back of the row this call just acted on.
        return LeaveRequestResult.Ok(
            (await GetAsync(id, Viewer.Everything, cancellationToken))!);
    }

    public async Task<LeaveQuoteDto> QuoteAsync(
        LeaveQuoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        Validation check = await ValidateAsync(request, cancellationToken);

        return new LeaveQuoteDto
        {
            TotalDays = check.TotalDays,
            AvailableBefore = check.Available,
            AvailableAfter = check.Available - check.TotalDays,
            NonWorkingDays = check.NonWorkingDays,
            Problems = check.Problems,

            // Asked even when the quote refuses. Somebody whose balance is short still
            // wants to know their cover is away before they go and rework the dates, and
            // a form that reveals one problem at a time gets abandoned.
            Warnings = await warnings.ForAsync(
                new LeaveWarnings.LeaveSubject(
                    request.ExcludeRequestId,
                    request.EmployeeId,
                    request.ReliefEmployeeId,
                    request.StartDate,
                    request.EndDate),
                viewer,
                cancellationToken),
            Message = check.Message,
        };
    }

    // Everything that decides whether a request can be made, in one place — so the quote
    // the form shows and the answer the submission gives cannot disagree.
    // The first blackout standing in the way, or null.
    //
    // The date overlap is done in the database so a company with years of past blackouts
    // does not fetch them all; the leave-type and department tests are done in memory
    // because both are jsonb lists, and a company has a handful of blackouts live at once.
    private async Task<LeaveBlackout?> BlockingBlackoutAsync(
        LeaveQuoteRequest request,
        Guid? departmentId,
        CancellationToken cancellationToken)
    {
        List<LeaveBlackout> candidates = await dbContext.LeaveBlackouts
            .AsNoTracking()
            .Where(blackout => blackout.IsActive
                && blackout.StartDate <= request.EndDate
                && blackout.EndDate >= request.StartDate)
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates.FirstOrDefault(blackout => blackout.Blocks(
            request.StartDate, request.EndDate, request.LeaveTypeId, departmentId));
    }

    // Where somebody works, which two separate rules need: a blackout can cover one
    // department, and a closure day can exempt one. Loaded once per validation rather
    // than once per rule.
    private Task<Guid?> DepartmentOfAsync(Guid employeeId, CancellationToken cancellationToken) =>
        dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.DepartmentId)
            .FirstOrDefaultAsync(cancellationToken);

    // For asking WorkingDays about the pattern alone. Holidays are reported separately
    // below, each under its own name, so folding them in here would list a bank holiday
    // twice.
    private static readonly HashSet<DateOnly> EmptyHolidays = [];

    // The week this employee is contracted to, or null when no schedule is recorded.
    //
    // Their allowance is already pro-rated against this same schedule — the scheme
    // resolver reads Days.Count for it — so costing a request against a flat Monday to
    // Friday charges a part-timer the reduction twice: once on what they are given, and
    // again on every day they ask for.
    //
    // Deliberately not filtered on IsActive, to match the allowance side. A schedule
    // switched off is still the pattern somebody is on until they are moved to another,
    // and disagreeing with the entitlement calculation is worse than either answer.
    private async Task<IReadOnlySet<DayOfWeek>?> PatternOfAsync(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        Guid? scheduleId = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.WorkScheduleId)
            .FirstOrDefaultAsync(cancellationToken);

        if (scheduleId is not Guid id)
        {
            return null;
        }

        Domain.Attendance.WorkSchedule? schedule = await dbContext.WorkSchedules
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        return schedule is null ? null : schedule.Days.Keys.ToHashSet();
    }

    private async Task<Validation> ValidateAsync(
        LeaveQuoteRequest request,
        CancellationToken cancellationToken)
    {
        // The company's date, not the server's. Notice is counted from it and so is
        // "this is backdated", and an hour's offset either side of midnight moved both
        // by a day.
        DateOnly today = await tenantDay.TodayAsync(cancellationToken);
        LeaveYear year = await leaveYears.ForAsync(request.StartDate, cancellationToken);

        List<LeaveRequestOutcome> problems = [];

        if (request.EndDate < request.StartDate)
        {
            return Validation.Rejected(year, LeaveRequestOutcome.InvalidDates,
                "The end date is before the start date.");
        }

        if (request.IsHalfDay && request.StartDate != request.EndDate)
        {
            return Validation.Rejected(year, LeaveRequestOutcome.InvalidDates,
                "A half day can only be taken on a single date.");
        }

        // The scheme covering this person, for the four booking rules it carries. Asked
        // for today rather than the start date: "how much notice do you owe" is a fact
        // about them now, and a scheme change dated between the two would otherwise
        // judge the request by terms they are not yet on.
        LeaveScheme? scheme = (await schemes.ForAsync([request.EmployeeId], today, cancellationToken))
            .SchemeOf(request.EmployeeId);

        if (request.IsHalfDay && scheme is { AllowHalfDays: false })
        {
            return Validation.Rejected(year, LeaveRequestOutcome.InvalidDates,
                "Your leave scheme does not allow half day leave.");
        }

        LeavePolicy? policy = await dbContext.LeavePolicies
            .AsNoTracking()
            .FirstOrDefaultAsync(
                candidate => candidate.LeaveTypeId == request.LeaveTypeId && candidate.IsActive,
                cancellationToken);

        bool typeExists = await dbContext.LeaveTypes
            .AnyAsync(type => type.Id == request.LeaveTypeId && type.IsActive, cancellationToken);

        if (!typeExists)
        {
            return Validation.Rejected(year, LeaveRequestOutcome.UnknownLeaveType,
                "That kind of leave is not available.");
        }

        if (policy is null)
        {
            return Validation.Rejected(year, LeaveRequestOutcome.NoPolicy,
                "No policy is configured for that kind of leave.");
        }

        // The employee's department decides which closure days apply to them: a day the
        // warehouse works through costs them a day of leave like any other.
        Guid? departmentId = await DepartmentOfAsync(request.EmployeeId, cancellationToken);

        IReadOnlyList<(DateOnly Date, string Name)> named = await holidays.NamedAsync(
            request.StartDate, request.EndDate, departmentId, cancellationToken);

        HashSet<DateOnly> holidayDates = [.. named.Select(holiday => holiday.Date)];

        IReadOnlySet<DayOfWeek>? pattern = await PatternOfAsync(
            request.EmployeeId, cancellationToken);

        decimal totalDays = WorkingDays.ForRequest(
            request.StartDate,
            request.EndDate,
            request.IsHalfDay,
            holidayDates,
            policy.ExcludePublicHolidays,
            pattern);

        List<LeaveNonWorkingDayDto> nonWorking = NonWorkingDays(
            request.StartDate, request.EndDate, named, policy.ExcludePublicHolidays, pattern);

        if (totalDays <= 0m)
        {
            return Validation.Rejected(year, LeaveRequestOutcome.NoWorkingDays,
                "You are not down to work on any day in that range.",
                nonWorking);
        }

        string? message = null;

        // Notice is measured from today to the first day off.
        //
        // The scheme may only make a rule the policy already has stricter. A policy
        // asking for no notice is a statement that notice does not apply to this kind of
        // leave — sickness, compassionate — and a scheme-wide figure must not turn being
        // ill into something to plan twenty-eight days ahead.
        int minNotice = policy.MinNoticeDays > 0
            ? Math.Max(policy.MinNoticeDays, scheme?.MinNoticeDays ?? 0)
            : 0;

        // Every date is measured, including today and dates already past. This used to
        // be guarded by StartDate > today, which exempted the first day from the rule
        // entirely: a fortnight's notice was satisfied by asking on the morning, and a
        // backdated request escaped it altogether. What protects backdated sickness is
        // the policy's own zero above, which is the rule saying so — not a date guard
        // that silently exempts every policy that does ask for notice.
        if (minNotice > 0)
        {
            int notice = request.StartDate.DayNumber - today.DayNumber;

            if (notice < minNotice)
            {
                problems.Add(LeaveRequestOutcome.InsufficientNotice);

                // A start date in the past has not been given short notice; it has been
                // given none, and saying "you have given -3" reads as a bug.
                message = notice < 0
                    ? $"This leave needs {minNotice} days' notice and has already started."
                    : $"This leave needs {minNotice} days' notice; "
                        + $"you have given {notice}.";
            }
        }

        // Same rule as notice: the scheme tightens a limit that exists and never creates
        // one. A policy with no maximum is unlimited on purpose — long-term sickness is
        // the case that matters — and a scheme-wide cap of twenty-eight days must not
        // start refusing somebody's fourth month off sick.
        int maxConsecutive = policy.MaxConsecutiveDays > 0 && scheme is { MaxConsecutiveDays: > 0 }
            ? Math.Min(policy.MaxConsecutiveDays, scheme.MaxConsecutiveDays)
            : policy.MaxConsecutiveDays;

        if (maxConsecutive > 0 && totalDays > maxConsecutive)
        {
            problems.Add(LeaveRequestOutcome.TooLong);
            message ??= $"This leave allows at most {maxConsecutive} days at a time.";
        }

        // Checked before the balance, because a blackout is about the dates rather than
        // the person: being told to pick different dates is more useful than being told
        // how many days are left over dates that were never available.
        LeaveBlackout? blackout =
            await BlockingBlackoutAsync(request, departmentId, cancellationToken);

        if (blackout is not null)
        {
            problems.Add(LeaveRequestOutcome.Blackout);
            message ??= blackout.Reason
                ?? $"Leave cannot be booked over {blackout.Name} "
                + $"({blackout.StartDate:d MMM} to {blackout.EndDate:d MMM}).";
        }

        // The request being amended is left out: it is Pending, so it occupies its own
        // dates and would read as an overlap with itself. Everybody else's bookings, and
        // this person's other ones, still block it.
        bool overlaps = await dbContext.LeaveRequests.AnyAsync(
            existing => existing.EmployeeId == request.EmployeeId
                && existing.Id != request.ExcludeRequestId
                && existing.StartDate <= request.EndDate
                && existing.EndDate >= request.StartDate
                && (existing.Status == LeaveRequestStatus.Pending
                    || existing.Status == LeaveRequestStatus.Approved),
            cancellationToken);

        if (overlaps)
        {
            problems.Add(LeaveRequestOutcome.Overlaps);
            message ??= "There is already leave booked over those dates.";
        }

        LeaveBalanceDto? balance = await balances.ForAsync(
            request.EmployeeId, request.LeaveTypeId, request.StartDate, cancellationToken);

        decimal available = balance?.Available ?? 0m;

        // Give back what the request being amended is already holding, or the edit is
        // measured against a balance its own days have come out of: six days booked out
        // of ten, amended to eight, would read as asking for fourteen.
        //
        // Only when it is the same leave type and the same leave year — the days are
        // reserved against that pair, and returning them to a different pot would invent
        // entitlement. A request that reserves nothing (rejected, cancelled) gives
        // nothing back.
        if (request.ExcludeRequestId is Guid amending)
        {
            decimal held = await dbContext.LeaveRequests
                .AsNoTracking()
                .Where(existing => existing.Id == amending
                    && existing.LeaveTypeId == request.LeaveTypeId
                    && existing.LeaveYearStart == year.Start
                    && (existing.Status == LeaveRequestStatus.Pending
                        || existing.Status == LeaveRequestStatus.Approved))
                .Select(existing => (decimal?)existing.TotalDays)
                .FirstOrDefaultAsync(cancellationToken) ?? 0m;

            available += held;
        }

        // Unpaid leave has no entitlement to run down, so a balance check would refuse
        // every request. The limit there is what a manager will agree to, which is what
        // the approval chain is for.
        // The one scheme rule that relaxes rather than tightens, and the only one with no
        // policy equivalent to defer to. A company that has turned it on has decided a
        // negative balance is theirs to allow, so how far somebody may go into next
        // year's allowance becomes a question for the approver.
        bool allowNegative = scheme is { AllowNegativeBalance: true };

        if (policy.DaysPerYear > 0m && totalDays > available && !allowNegative)
        {
            problems.Add(LeaveRequestOutcome.InsufficientBalance);
            message ??= $"You have {available} days left and asked for {totalDays}.";
        }

        return new Validation
        {
            Year = year,
            TotalDays = totalDays,
            Available = available,
            NonWorkingDays = nonWorking,
            Problems = problems,
            Message = message,
        };
    }

    // Why ten calendar days cost six. Listed rather than summarised, because "4 days
    // excluded" invites somebody to check and find nothing to check against.
    private static List<LeaveNonWorkingDayDto> NonWorkingDays(
        DateOnly start,
        DateOnly end,
        IReadOnlyList<(DateOnly Date, string Name)> holidays,
        bool excludeHolidays,
        IReadOnlySet<DayOfWeek>? pattern = null)
    {
        List<LeaveNonWorkingDayDto> days = [];

        for (DateOnly day = start; day <= end; day = day.AddDays(1))
        {
            // Asked of WorkingDays rather than decided here, so the breakdown and the
            // figure it explains cannot disagree about which days were free.
            if (!WorkingDays.IsWorkingDay(day, EmptyHolidays, false, pattern))
            {
                days.Add(new LeaveNonWorkingDayDto
                {
                    Date = day,

                    // "Weekend" is still the honest word for most people. Somebody on a
                    // three-day week is not having a four-day weekend, and saying so
                    // would read as a mistake on their own screen.
                    Reason = pattern is { Count: > 0 }
                        && day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
                            ? "Not a working day for you"
                            : "Weekend",
                });

                continue;
            }

            if (!excludeHolidays)
            {
                continue;
            }

            string? name = holidays
                .Where(holiday => holiday.Date == day)
                .Select(holiday => holiday.Name)
                .FirstOrDefault();

            if (name is not null)
            {
                days.Add(new LeaveNonWorkingDayDto { Date = day, Reason = name });
            }
        }

        return days;
    }

    // What the caller may see, which no filter on the query can widen. A leave reason
    // is often medical, so this register had the most to lose from being unscoped.
    private IQueryable<LeaveRequest> Narrow(IQueryable<LeaveRequest> requests, Viewer viewer)
    {
        if (viewer.ReachesEveryone)
        {
            return requests;
        }

        IQueryable<Guid> reachable = reach.IdsOf(viewer);

        return requests.Where(request => reachable.Contains(request.EmployeeId));
    }

    private IQueryable<LeaveRequest> Filter(LeaveRequestQuery query)
    {
        IQueryable<LeaveRequest> requests = dbContext.LeaveRequests;

        if (query.EmployeeId is Guid employeeId)
        {
            requests = requests.Where(request => request.EmployeeId == employeeId);
        }

        if (query.LeaveTypeId is Guid leaveTypeId)
        {
            requests = requests.Where(request => request.LeaveTypeId == leaveTypeId);
        }

        if (query.Status is LeaveRequestStatus status)
        {
            requests = requests.Where(request => request.Status == status);
        }

        if (query.DepartmentId is Guid departmentId)
        {
            requests = requests.Where(request => dbContext.Employees
                .Any(employee => employee.Id == request.EmployeeId
                    && employee.DepartmentId == departmentId));
        }

        // Overlap, not containment: a fortnight beginning last Friday is still absence
        // during this week, and a calendar that hid it would show the office fully
        // staffed when it is not.
        if (query.From is DateOnly from)
        {
            requests = requests.Where(request => request.EndDate >= from);
        }

        if (query.To is DateOnly to)
        {
            requests = requests.Where(request => request.StartDate <= to);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string term = $"%{query.Search.Trim()}%";

            requests = requests.Where(request => dbContext.Employees
                .Any(employee => employee.Id == request.EmployeeId
                    && EF.Functions.ILike(employee.FirstName + " " + employee.LastName, term)));
        }

        return requests;
    }

    private IQueryable<LeaveRequestDto> Project(IQueryable<LeaveRequest> requests) =>
        requests.Select(request => new LeaveRequestDto
        {
            Id = request.Id,
            EmployeeId = request.EmployeeId,

            // Read through rather than copied, so somebody who married between booking
            // and going is not filed under the wrong name.
            EmployeeName = dbContext.Employees
                .Where(employee => employee.Id == request.EmployeeId)
                .Select(employee => employee.FirstName + " " + employee.LastName)
                .FirstOrDefault() ?? "Unknown",
            JobTitle = dbContext.Employees
                .Where(employee => employee.Id == request.EmployeeId)
                .Select(employee => employee.JobTitle)
                .FirstOrDefault(),
            DepartmentName = dbContext.Employees
                .Where(employee => employee.Id == request.EmployeeId)
                .SelectMany(employee => dbContext.Departments
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name))
                .FirstOrDefault(),
            LeaveTypeId = request.LeaveTypeId,
            LeaveTypeName = dbContext.LeaveTypes
                .Where(type => type.Id == request.LeaveTypeId)
                .Select(type => type.Name)
                .FirstOrDefault() ?? "Unknown",
            StartDate = request.StartDate,
            EndDate = request.EndDate,
            TotalDays = request.TotalDays,
            IsHalfDay = request.IsHalfDay,
            HalfDayPeriod = request.HalfDayPeriod,
            Status = request.Status,
            Reason = request.Reason,
            Notes = request.Notes,
            ReliefEmployeeId = request.ReliefEmployeeId,
            ReliefEmployeeName = dbContext.Employees
                .Where(employee => employee.Id == request.ReliefEmployeeId)
                .Select(employee => employee.FirstName + " " + employee.LastName)
                .FirstOrDefault(),
            ContactPhone = request.ContactPhone,
            ContactAddress = request.ContactAddress,
            SubmittedAt = request.SubmittedAt,
            DecidedAt = request.DecidedAt,
            CancelledAt = request.CancelledAt,
            CancellationReason = request.CancellationReason,

            // Filled after materialising: the chain is a service call, not something a
            // projection can reach into.
            Approval = null,
        });

    private async Task<IReadOnlyList<LeaveRequestDto>> WithApprovalsAsync(
        List<LeaveRequestDto> requests,
        CancellationToken cancellationToken)
    {
        if (requests.Count == 0)
        {
            return requests;
        }

        IReadOnlyDictionary<Guid, ApprovalDto> chains = await approvals.LatestForSubjectsAsync(
            LeaveSubject.Type, [.. requests.Select(request => request.Id)], cancellationToken);

        return
        [
            .. requests.Select(request => request with
            {
                Approval = chains.GetValueOrDefault(request.Id),
            }),
        ];
    }

    // Who else is off, for every row of the page rather than for one request.
    //
    // On the page and not only on a single read because the review screen opens its modal
    // from the row it already has, so a warning that only arrived on GET /leave/{id}
    // would never be shown. Three queries for the whole page, however long it is — see
    // LeaveWarnings.
    //
    // Only the undecided ones. A warning is there to inform a decision, and "approving
    // this request would leave only 2 of 9 available" is not true of a request that was
    // approved last month.
    private async Task<List<LeaveRequestDto>> WithWarningsAsync(
        IReadOnlyList<LeaveRequestDto> requests,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        List<LeaveRequestDto> undecided =
            [.. requests.Where(request => request.Status == LeaveRequestStatus.Pending)];

        if (undecided.Count == 0)
        {
            return [.. requests];
        }

        IReadOnlyList<IReadOnlyList<LeaveWarningDto>> found = await warnings.ForManyAsync(
            [
                .. undecided.Select(request => new LeaveWarnings.LeaveSubject(
                    request.Id,
                    request.EmployeeId,
                    request.ReliefEmployeeId,
                    request.StartDate,
                    request.EndDate)),
            ],
            viewer,
            cancellationToken);

        Dictionary<Guid, IReadOnlyList<LeaveWarningDto>> byRequest = [];

        for (int index = 0; index < undecided.Count; index++)
        {
            byRequest[undecided[index].Id] = found[index];
        }

        return
        [
            .. requests.Select(request => byRequest.TryGetValue(
                request.Id, out IReadOnlyList<LeaveWarningDto>? its)
                    ? request with { Warnings = its }
                    : request),
        ];
    }

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    // The leave type's own name, for the approval's title. "Compassionate leave" and
    // "Annual leave" are decided differently, so the register showing which is not a
    // nicety.
    private async Task<string> LeaveTypeNameAsync(
        Guid leaveTypeId,
        CancellationToken cancellationToken) =>
        await dbContext.LeaveTypes
            .AsNoTracking()
            .Where(type => type.Id == leaveTypeId)
            .Select(type => type.Name)
            .FirstOrDefaultAsync(cancellationToken)
        ?? "Leave";

    // "3–7 Mar · 5 days", or "3 Mar · half day". The dates and the cost, which is what
    // an approver decides on — and the cost is the snapshot, so an amendment later does
    // not rewrite what they were shown.
    private static string Describe(LeaveRequest booking) =>
        booking.IsHalfDay
            ? $"{booking.StartDate:d MMM} · half day"
            : booking.StartDate == booking.EndDate
                ? $"{booking.StartDate:d MMM} · 1 day"
                : $"{booking.StartDate:d MMM}–{booking.EndDate:d MMM} · "
                    + $"{booking.TotalDays:0.##} days";

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record Validation
    {
        public required LeaveYear Year { get; init; }

        public decimal TotalDays { get; init; }

        public decimal Available { get; init; }

        public IReadOnlyList<LeaveNonWorkingDayDto> NonWorkingDays { get; init; } = [];

        public IReadOnlyList<LeaveRequestOutcome> Problems { get; init; } = [];

        public string? Message { get; init; }

        public static Validation Rejected(
            LeaveYear year,
            LeaveRequestOutcome problem,
            string message,
            IReadOnlyList<LeaveNonWorkingDayDto>? nonWorking = null) =>
            new()
            {
                Year = year,
                Problems = [problem],
                Message = message,
                NonWorkingDays = nonWorking ?? [],
            };
    }
}
