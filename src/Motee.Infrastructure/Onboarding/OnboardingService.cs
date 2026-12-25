using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Audit;
using Motee.Application.Common;
using Motee.Application.Onboarding;
using Motee.Application.Tenancy;
using Motee.Application.Workflows;
using Motee.Domain.Approvals;
using Motee.Domain.Audit;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Employees;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Onboarding;

internal sealed class OnboardingService(
    MoteeDbContext dbContext,
    IApprovalService approvals,
    AvatarLinker avatars,
    ICurrentEmployee currentEmployee,
    IAuditTrail audit,
    IWorkflowTrigger workflows,
    IOnboardingCompletion completion,
    TimeProvider timeProvider) : IOnboardingService
{
    // What the engine files these approvals under. The engine never reads it — it stores
    // the pair and hands it back — but keeping it a named constant means the string that
    // starts a review and the string that finds one cannot drift apart.
    private const string SubjectType = OnboardingSubject.Type;

    public async Task<PagedResult<OnboardingDto>> ListAsync(
        OnboardingQuery query,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

        IQueryable<OnboardingRecord> matching = Filter(query, today);

        int total = await matching.CountAsync(cancellationToken);

        List<OnboardingDto> items = await Project(matching)
            // The ones who started soonest first: whoever is furthest into their first
            // weeks with something still outstanding is the one HR need to see.
            .OrderBy(record => record.StartDate ?? DateOnly.MaxValue)
            .ThenBy(record => record.EmployeeName)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<OnboardingDto>
        {
            Items = await HydrateAsync(items, today, cancellationToken),
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<OnboardingDto?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        DateOnly today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

        return await OneAsync(
            dbContext.OnboardingRecords.Where(item => item.Id == id), today, cancellationToken);
    }

    public async Task<OnboardingDto?> MineAsync(CancellationToken cancellationToken = default)
    {
        // Resolved through the shared service rather than inline. Users are not
        // tenant-scoped, so this query needs its own tenant clause, and having one
        // implementation of it beats repeating the clause per module and eventually
        // forgetting it.
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid employeeId)
        {
            return null;
        }

        DateOnly today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

        return await OneAsync(
            dbContext.OnboardingRecords.Where(item => item.EmployeeId == employeeId),
            today,
            cancellationToken);
    }

    private async Task<OnboardingDto?> OneAsync(
        IQueryable<OnboardingRecord> records,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        List<OnboardingDto> found = await Project(records).Take(1).ToListAsync(cancellationToken);

        return (await HydrateAsync(found, today, cancellationToken)).FirstOrDefault();
    }

    public async Task<OnboardingRecord> EnsureAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        OnboardingRecord? existing = await dbContext.OnboardingRecords
            .FirstOrDefaultAsync(record => record.EmployeeId == employeeId, cancellationToken);

        if (existing is not null)
        {
            return existing;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        OnboardingRecord record = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            Stage = OnboardingStage.PreBoarding,
            Submission = OnboardingSubmission.NotStarted,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.OnboardingRecords.Add(record);

        // Not saved here. The caller creating the employee owns the transaction, and an
        // onboarding record committed alongside an employee that then fails to save
        // would point at nobody.
        return record;
    }

    public async Task StartTasksAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        OnboardingRecord? record = await dbContext.OnboardingRecords
            .FirstOrDefaultAsync(item => item.EmployeeId == employeeId, cancellationToken);

        if (record is null)
        {
            return;
        }

        // Already has its work, by whatever route. The run service is idempotent per
        // workflow and subject as well, so this is the cheap check rather than the only
        // one — it also stops a second workflow being chosen for a record whose first
        // run was started by hand.
        bool running = await dbContext.WorkflowRuns
            .AsNoTracking()
            .AnyAsync(
                run => run.SubjectKind == RunSubjectKind.OnboardingRecord
                    && run.SubjectId == record.Id,
                cancellationToken);

        if (running)
        {
            return;
        }

        Joiner? joiner = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => new Joiner(
                employee.DepartmentId,
                employee.EmploymentType,
                employee.StartDate,
                employee.FirstName + " " + employee.LastName))
            .FirstOrDefaultAsync(cancellationToken);

        if (joiner is null)
        {
            return;
        }

        WorkflowTriggerResult fired = await workflows.FireAsync(
            new FireWorkflowRequest
            {
                On = WorkflowTriggerEvent.OnboardingInitiated,
                SubjectKind = RunSubjectKind.OnboardingRecord,
                SubjectId = record.Id,
                SubjectName = joiner.Name.Trim(),

                // Day one, not today. The seeded flow's offsets are written relative to
                // the start date — "ship equipment by day 16" is sixteen days from when
                // they start, not from when HR typed them in, and a hire entered three
                // months early would otherwise have a checklist entirely overdue.
                AnchorOn = joiner.StartDate,
                DepartmentId = joiner.DepartmentId,
                EmploymentType = joiner.EmploymentType,
                Context = WorkflowFacts.For(joiner.EmploymentType),
            },
            cancellationToken);

        record.WorkflowUnavailableReason = fired.Reason;
        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private sealed record Joiner(
        Guid? DepartmentId,
        EmploymentType? EmploymentType,
        DateOnly? StartDate,
        string Name);

    public async Task<OnboardingResult> SubmitAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        OnboardingRecord? record = await dbContext.OnboardingRecords
            .FirstOrDefaultAsync(item => item.EmployeeId == employeeId, cancellationToken);

        if (record is null)
        {
            return OnboardingResult.Failed(OnboardingOutcome.NotFound);
        }

        if (!OnboardingLifecycle.CanSubmit(record.Submission))
        {
            return OnboardingResult.Failed(OnboardingOutcome.NotAllowed);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        record.Submission = OnboardingSubmission.Submitted;
        record.SubmittedAt = now;
        record.UpdatedAt = now;

        // Only the routes where the joiner filled it in get a review. When HR typed the
        // record themselves — manual entry, bulk upload — there is nothing for a manager
        // to check that HR did not already have in front of them, and a chain there is
        // ceremony that leaves real approvals buried among rubber stamps.
        bool joinerFilledItIn = await dbContext.Employees
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.OnboardingMethod)
            .FirstOrDefaultAsync(cancellationToken) == OnboardingMethod.Invite;

        if (joinerFilledItIn)
        {
            ApprovalResult review = await approvals.StartAsync(
                new StartApprovalRequest
                {
                    DocumentType = ApprovalDocumentTypes.Onboarding,
                    SubjectType = SubjectType,
                    SubjectId = record.Id,
                    SubjectEmployeeId = employeeId,

                    // Who is joining, which is the whole of what this review is
                    // about — the register's other columns already say it is an
                    // onboarding pack awaiting review.
                    Title = "Joiner pack review",
                    Summary = await NameOfAsync(employeeId, cancellationToken),
                },
                cancellationToken);

            if (!review.Succeeded)
            {
                // The submission stands even when the review cannot start. Refusing it
                // would leave the joiner unable to hand in their pack because of a
                // configuration problem that is not theirs and that they cannot fix.
                //
                // Kept, rather than discarded as it used to be. The caller here is
                // invitation acceptance, which ignores this outcome on purpose — so
                // without writing it down, the fact that nobody can review this pack
                // existed for the length of one method call and then did not.
                record.ReviewUnavailableReason =
                    review.Reason ?? "No approval chain could be started for this onboarding.";

                await dbContext.SaveChangesAsync(cancellationToken);

                return OnboardingResult.Failed(OnboardingOutcome.ReviewUnstartable);
            }

            record.ApprovalInstanceId = review.Approval!.Id;

            // A chain started, so any earlier explanation is stale. Left behind it
            // would have a reviewed pack still claiming nobody could review it.
            record.ReviewUnavailableReason = null;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // Handing the pack in can be the last thing it was waiting for: a joiner at a
        // company with no approval route and no required tasks is finished the moment
        // they submit, and making somebody notice and press a button is how a record that
        // needed nothing sits on the pipeline for a fortnight.
        //
        // After the save and outside the gate check above, because a submission that
        // cannot start its review deliberately stands — and that record does not pass its
        // review gate, so nothing completes here.
        await completion.TryCompleteAsync(record.Id, cancellationToken);

        return await ResultFor(record, cancellationToken);
    }

    public async Task<OnboardingResult> MoveAsync(
        Guid id,
        OnboardingStage stage,
        CancellationToken cancellationToken = default)
    {
        OnboardingRecord? record = await dbContext.OnboardingRecords
            .FirstOrDefaultAsync(item => item.Id == id, cancellationToken);

        if (record is null)
        {
            return OnboardingResult.Failed(OnboardingOutcome.NotFound);
        }

        if (!OnboardingLifecycle.CanMove(record.Stage, stage))
        {
            return OnboardingResult.Failed(OnboardingOutcome.NotAllowed);
        }

        DateTimeOffset moved = timeProvider.GetUtcNow();

        record.Stage = stage;

        // Stamped so the daily job stops working this record's stage out from the start
        // date. Somebody has looked at it and decided, and a job that moved it back the
        // next morning would be arguing with the person who knows why.
        record.StageSetManuallyAt = moved;
        record.UpdatedAt = moved;

        await dbContext.SaveChangesAsync(cancellationToken);

        return await ResultFor(record, cancellationToken);
    }

    public async Task<OnboardingResult> CompleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        OnboardingRecord? record = await dbContext.OnboardingRecords
            .FirstOrDefaultAsync(item => item.Id == id, cancellationToken);

        if (record is null)
        {
            return OnboardingResult.Failed(OnboardingOutcome.NotFound);
        }

        if (OnboardingLifecycle.IsFinal(record.Stage))
        {
            return OnboardingResult.Failed(OnboardingOutcome.NotAllowed);
        }

        OnboardingGates gates = await GatesAsync(record, cancellationToken);

        // A pack the joiner filled in with no chain behind it is one nobody has read.
        // That used to count as approved — so a company with no approval route signed off
        // its first joiners unexamined, which is the opposite of what the review is for.
        // It is still closable, with a reason, through CloseAsync.
        if (!OnboardingLifecycle.CanComplete(gates))
        {
            return OnboardingResult.Failed(Refusal(gates));
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        record.Stage = OnboardingStage.Completed;
        record.CompletedAt = now;
        record.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return await ResultFor(record, cancellationToken);
    }

    public async Task<OnboardingResult> CloseAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return OnboardingResult.Failed(OnboardingOutcome.ReasonRequired);
        }

        OnboardingRecord? record = await dbContext.OnboardingRecords
            .FirstOrDefaultAsync(item => item.Id == id, cancellationToken);

        if (record is null)
        {
            return OnboardingResult.Failed(OnboardingOutcome.NotFound);
        }

        if (OnboardingLifecycle.IsFinal(record.Stage))
        {
            return OnboardingResult.Failed(OnboardingOutcome.NotAllowed);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        record.Stage = OnboardingStage.Completed;
        record.CompletedAt = now;
        record.ClosedEarlyReason = reason.Trim();
        record.UpdatedAt = now;

        // Who decided and what they said. The change-tracking trail records that the
        // record moved to Completed; it cannot say that somebody chose to close it over
        // open gates, and that is the only thing that makes this distinguishable from an
        // ordinary completion afterwards.
        audit.Record(
            AuditAction.Approve,
            "onboarding",
            $"Onboarding closed early: {record.ClosedEarlyReason}",
            record.Id,
            nameof(OnboardingRecord));

        await dbContext.SaveChangesAsync(cancellationToken);

        return await ResultFor(record, cancellationToken);
    }

    // The gate that is open, in the order somebody would act on them. Three outcomes
    // rather than one refusal, because "cannot complete" with nothing said is the kind of
    // answer people work around.
    private static OnboardingOutcome Refusal(OnboardingGates gates) =>
        !gates.PackSubmitted
            ? OnboardingOutcome.NotAllowed
            : !gates.ReviewApproved
                ? OnboardingOutcome.ReviewIncomplete
                : OnboardingOutcome.TasksIncomplete;

    // Where this record's three gates stand, read through the DTO so the single-record
    // path and the list cannot come to different answers about the same joiner.
    private async Task<OnboardingGates> GatesAsync(
        OnboardingRecord record,
        CancellationToken cancellationToken) =>
        (await GetAsync(record.Id, cancellationToken))?.Gates
        ?? new OnboardingGates(false, false, false);

    private IQueryable<OnboardingRecord> Filter(OnboardingQuery query, DateOnly today)
    {
        IQueryable<OnboardingRecord> records = dbContext.OnboardingRecords;

        if (query.Stage.HasValue)
        {
            records = records.Where(record => record.Stage == query.Stage.Value);
        }

        if (query.Submission.HasValue)
        {
            records = records.Where(record => record.Submission == query.Submission.Value);
        }

        if (query.DepartmentId.HasValue)
        {
            records = records.Where(record => dbContext.Employees
                .Any(employee => employee.Id == record.EmployeeId
                    && employee.DepartmentId == query.DepartmentId.Value));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string term = $"%{query.Search.Trim()}%";

            records = records.Where(record => dbContext.Employees
                .Any(employee => employee.Id == record.EmployeeId
                    && (EF.Functions.ILike(employee.FirstName + " " + employee.LastName, term)
                        || EF.Functions.ILike(employee.Email ?? string.Empty, term)
                        || EF.Functions.ILike(employee.JobTitle ?? string.Empty, term))));
        }

        if (query.Overdue.HasValue)
        {
            // The one place the rule has to be SQL, because filtering happens in the
            // database. The projection cannot share this expression — it reaches across
            // to the employee for the start date — so it computes the flag in C# from
            // the fields it already selected, and OnboardingOverdueTests asserts the two
            // agree. A comment would not have caught them drifting; that test will.
            records = query.Overdue.Value
                ? records.Where(record =>
                    record.Submission != OnboardingSubmission.Submitted
                    && record.Stage != OnboardingStage.Completed
                    && dbContext.Employees.Any(employee => employee.Id == record.EmployeeId
                        && employee.StartDate != null
                        && employee.StartDate <= today))
                : records.Where(record =>
                    record.Submission == OnboardingSubmission.Submitted
                    || record.Stage == OnboardingStage.Completed
                    || !dbContext.Employees.Any(employee => employee.Id == record.EmployeeId
                        && employee.StartDate != null
                        && employee.StartDate <= today));
        }

        if (query.NeedsAttention == true)
        {
            // The three ways a record stops being able to finish on its own, every one of
            // them the company's own configuration rather than the joiner's doing:
            // nobody could be found to review the pack, the checklist has work already
            // past its date, or there is no checklist because no workflow applied.
            //
            // Open records only. A completed one is not waiting for anybody, however it
            // got there — a closed-early record carries its reason instead.
            records = records.Where(record =>
                record.Stage != OnboardingStage.Completed
                && (record.ReviewUnavailableReason != null
                    || (record.WorkflowUnavailableReason != null
                        && !dbContext.WorkflowRuns.Any(run =>
                            run.SubjectKind == RunSubjectKind.OnboardingRecord
                            && run.SubjectId == record.Id))
                    || dbContext.RunTasks.Any(task =>
                        dbContext.WorkflowRuns.Any(run =>
                            run.Id == task.RunId
                            && run.SubjectKind == RunSubjectKind.OnboardingRecord
                            && run.SubjectId == record.Id
                            && run.CancelledAt == null)
                        && (task.Priority == WorkflowTaskPriority.Critical
                            || task.Priority == WorkflowTaskPriority.High)
                        && task.State != RunTaskState.Completed
                        && task.State != RunTaskState.Skipped
                        && task.DueOn < today)));
        }

        return records;
    }

    // Their start date has passed and their pack is still not in. Somebody who starts
    // next month is not late; somebody who started last week and has submitted nothing is
    // exactly who HR opened this screen to find.
    private static bool IsOverdue(OnboardingDto record, DateOnly today) =>
        record.Submission != OnboardingSubmission.Submitted
        && record.Stage != OnboardingStage.Completed
        && record.StartDate.HasValue
        && record.StartDate.Value <= today;

    private IQueryable<OnboardingDto> Project(IQueryable<OnboardingRecord> records) =>
        records.Select(record => new OnboardingDto
        {
            Id = record.Id,
            EmployeeId = record.EmployeeId,

            // Read through from the employee rather than copied, so somebody who corrects
            // the spelling of their name is not left misspelled on this screen.
            EmployeeName = dbContext.Employees
                .Where(employee => employee.Id == record.EmployeeId)
                .Select(employee => employee.FirstName + " " + employee.LastName)
                .FirstOrDefault() ?? "Unknown",
            Email = dbContext.Employees
                .Where(employee => employee.Id == record.EmployeeId)
                .Select(employee => employee.Email)
                .FirstOrDefault() ?? string.Empty,
            JobTitle = dbContext.Employees
                .Where(employee => employee.Id == record.EmployeeId)
                .Select(employee => employee.JobTitle)
                .FirstOrDefault(),
            DepartmentName = dbContext.Employees
                .Where(employee => employee.Id == record.EmployeeId)
                .SelectMany(employee => dbContext.Departments
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name))
                .FirstOrDefault(),
            AvatarFileId = dbContext.Employees
                .Where(employee => employee.Id == record.EmployeeId)
                .Select(employee => employee.AvatarFileId)
                .FirstOrDefault(),
            StartDate = dbContext.Employees
                .Where(employee => employee.Id == record.EmployeeId)
                .Select(employee => employee.StartDate)
                .FirstOrDefault(),
            Method = dbContext.Employees
                .Where(employee => employee.Id == record.EmployeeId)
                .Select(employee => employee.OnboardingMethod)
                .FirstOrDefault(),
            Stage = record.Stage,
            Submission = record.Submission,
            SubmittedAt = record.SubmittedAt,
            CompletedAt = record.CompletedAt,
            ReviewUnavailableReason = record.ReviewUnavailableReason,

            // Found by subject rather than stored. The run table already enforces one
            // run per subject, and this answer survives a run started late by its own
            // offset, cancelled, or begun by hand before the event fired — a column
            // would be corrected by none of those.
            RunId = dbContext.WorkflowRuns
                .Where(run => run.SubjectKind == RunSubjectKind.OnboardingRecord
                    && run.SubjectId == record.Id)
                .Select(run => (Guid?)run.Id)
                .FirstOrDefault(),
            WorkflowUnavailableReason = record.WorkflowUnavailableReason,
            ClosedEarlyReason = record.ClosedEarlyReason,
            WorkflowTitle = dbContext.WorkflowRuns
                .Where(run => run.SubjectKind == RunSubjectKind.OnboardingRecord
                    && run.SubjectId == record.Id)
                .SelectMany(run => dbContext.Workflows
                    .Where(workflow => workflow.Id == run.WorkflowId)
                    .Select(workflow => workflow.Title))
                .FirstOrDefault(),

            // The checklist, counted in the same statement. One query for a page of
            // fifty rather than a run lookup each, which is the whole requirement: the
            // pipeline screen renders from one call.
            TasksTotal = dbContext.RunTasks.Count(task =>
                dbContext.WorkflowRuns.Any(run =>
                    run.Id == task.RunId
                    && run.SubjectKind == RunSubjectKind.OnboardingRecord
                    && run.SubjectId == record.Id
                    && run.CancelledAt == null)),
            TasksDone = dbContext.RunTasks.Count(task =>
                dbContext.WorkflowRuns.Any(run =>
                    run.Id == task.RunId
                    && run.SubjectKind == RunSubjectKind.OnboardingRecord
                    && run.SubjectId == record.Id
                    && run.CancelledAt == null)
                && (task.State == RunTaskState.Completed
                    || task.State == RunTaskState.Skipped)),

            // Critical and high, the rule the builder and the joiner's screen already
            // read. Spelled out rather than calling RunProgress.IsRequired, which a
            // projection cannot translate.
            RequiredTasksOutstanding = dbContext.RunTasks.Count(task =>
                dbContext.WorkflowRuns.Any(run =>
                    run.Id == task.RunId
                    && run.SubjectKind == RunSubjectKind.OnboardingRecord
                    && run.SubjectId == record.Id
                    && run.CancelledAt == null)
                && (task.Priority == WorkflowTaskPriority.Critical
                    || task.Priority == WorkflowTaskPriority.High)
                && task.State != RunTaskState.Completed
                && task.State != RunTaskState.Skipped),

            // All four are filled after materialising. The review is a service call, the
            // avatar link has to be signed, the overdue flag needs a comparison the
            // projection would have to reach back across to the employee to make, and the
            // gates need the review's own answer.
            // Gates is left at its default rather than written here: a constant value of
            // its type in a projection is something EF refuses outright.
            IsOverdue = false,
            AvatarUrl = null,
            Review = null,
        });

    private async Task<OnboardingResult> ResultFor(
        OnboardingRecord record,
        CancellationToken cancellationToken)
    {
        OnboardingDto? dto = await GetAsync(record.Id, cancellationToken);

        return dto is null
            ? OnboardingResult.Failed(OnboardingOutcome.NotFound)
            : OnboardingResult.Ok(dto);
    }

    // Everything a projection could not produce: the flag needing today's date, the link
    // needing signing, and the review living in another service.
    //
    // Batched rather than per row. The list is the screen HR leave open, and a query per
    // joiner is how a page of twenty-five becomes fifty round trips.
    private async Task<IReadOnlyList<OnboardingDto>> HydrateAsync(
        List<OnboardingDto> records,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return records;
        }

        IReadOnlyDictionary<Guid, string> avatarUrls = await avatars.UrlsForAsync(
            records.Select(record => record.AvatarFileId), cancellationToken);

        IReadOnlyDictionary<Guid, ApprovalDto> reviews = await approvals.LatestForSubjectsAsync(
            SubjectType, [.. records.Select(record => record.Id)], cancellationToken);

        IReadOnlyDictionary<Guid, NextTask> nextTasks =
            await NextTasksAsync([.. records.Select(record => record.Id)], cancellationToken);

        return
        [
            .. records.Select(record => record with
            {
                IsOverdue = IsOverdue(record, today),
                AvatarUrl = record.AvatarFileId is Guid fileId
                    && avatarUrls.TryGetValue(fileId, out string? url)
                        ? url
                        : null,
                Review = reviews.GetValueOrDefault(record.Id),

                // The reviews are already in hand, so the three gates cost nothing
                // further. Null where there is no chain, which the rule reads together
                // with the method: no chain on a joiner's own pack means nobody has read
                // it, and that is not the same as not needing a review.
                Gates = OnboardingLifecycle.Gates(
                    record.Submission,
                    record.Method,
                    reviews.TryGetValue(record.Id, out ApprovalDto? review)
                        ? review.Status == ApprovalStatus.Approved
                        : null,
                    record.RequiredTasksOutstanding),

                // A run that exists answers the question the reason was there to
                // answer. Suppressed rather than deleted on the way in, because the
                // thing that clears it — a workflow starting, which for an offset
                // workflow is a job waking up hours later — never comes back to this
                // row, and a pack with tasks still claiming it has none is worse than
                // one that never explained itself.
                WorkflowUnavailableReason = record.RunId is null
                    ? record.WorkflowUnavailableReason
                    : null,
                WaitingOn = WaitingOn(
                    record,
                    OnboardingLifecycle.Gates(
                        record.Submission,
                        record.Method,
                        reviews.TryGetValue(record.Id, out ApprovalDto? settled)
                            ? settled.Status == ApprovalStatus.Approved
                            : null,
                        record.RequiredTasksOutstanding),
                    reviews.GetValueOrDefault(record.Id),
                    nextTasks.GetValueOrDefault(record.Id)),
            }),
        ];
    }

    private sealed record NextTask(
        string Title,
        string AssigneeName,
        Guid? AssigneeEmployeeId,
        Guid? AssigneeAccessLevelId,
        DateOnly DueOn,
        int Sequence);

    // The next open required task on each record's checklist, for the whole page in one
    // query.
    //
    // A query per record would be the obvious way and is the thing the pipeline screen
    // cannot afford: fifty joiners is fifty round trips, and this column is on every row.
    private async Task<IReadOnlyDictionary<Guid, NextTask>> NextTasksAsync(
        IReadOnlyList<Guid> recordIds,
        CancellationToken cancellationToken)
    {
        List<(Guid RecordId, NextTask Task)> open = await (
            from task in dbContext.RunTasks.AsNoTracking()
            join run in dbContext.WorkflowRuns on task.RunId equals run.Id
            where run.SubjectKind == RunSubjectKind.OnboardingRecord
                && recordIds.Contains(run.SubjectId)
                && run.CancelledAt == null
                && (task.Priority == WorkflowTaskPriority.Critical
                    || task.Priority == WorkflowTaskPriority.High)
                && task.State != RunTaskState.Completed
                && task.State != RunTaskState.Skipped
            select new ValueTuple<Guid, NextTask>(
                run.SubjectId,
                new NextTask(
                    task.Title,
                    task.AssigneeName,
                    task.AssigneeEmployeeId,
                    task.AssigneeAccessLevelId,
                    task.DueOn,
                    task.Sequence)))
            .ToListAsync(cancellationToken);

        // Earliest due, then the order the workflow puts them in. Two tasks due the same
        // day are not equally next — the builder's sequence is somebody's judgement about
        // which comes first.
        return open
            .GroupBy(row => row.RecordId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(row => row.Task)
                    .OrderBy(task => task.DueOn)
                    .ThenBy(task => task.Sequence)
                    .First());
    }

    // The single next blocker, in the order somebody would act on it.
    //
    // Deliberately the same order as the gates, so a row and the refusal from
    // CompleteAsync never disagree about what is holding a record up.
    private static WaitingOnDto WaitingOn(
        OnboardingDto record,
        OnboardingGates gates,
        ApprovalDto? review,
        NextTask? next)
    {
        if (!gates.PackSubmitted)
        {
            return new WaitingOnDto
            {
                Kind = WaitingOnKind.Joiner,
                Label = $"Joiner pack: {record.EmployeeName}",
                EmployeeId = record.EmployeeId,
            };
        }

        if (!gates.ReviewApproved)
        {
            // No chain at all, and the joiner handed their pack in. Nobody holds this,
            // so the label says the thing to fix rather than naming a person who does
            // not exist.
            if (review?.CurrentStep is not ApprovalStepDto step)
            {
                return new WaitingOnDto
                {
                    Kind = WaitingOnKind.Reviewer,
                    Label = record.ReviewUnavailableReason is string reason
                        ? $"Pack review: {reason}"
                        : "Pack review: no reviewer",
                };
            }

            return new WaitingOnDto
            {
                Kind = WaitingOnKind.Reviewer,
                Label = $"Pack review: {step.ResolvedName ?? step.Label}",
                EmployeeId = step.ResolvedEmployeeId,
                AccessLevelId = step.ResolvedRoleId,
            };
        }

        if (!gates.TasksDone && next is not null)
        {
            return new WaitingOnDto
            {
                Kind = WaitingOnKind.Task,
                Label = $"{next.Title}: {next.AssigneeName}",
                EmployeeId = next.AssigneeEmployeeId,
                AccessLevelId = next.AssigneeAccessLevelId,
            };
        }

        return new WaitingOnDto { Kind = WaitingOnKind.None, Label = "Nothing outstanding" };
    }

    // Who the pack belongs to, for the approval's summary. Snapshotted into the
    // approval at submission rather than read through later: a register row saying
    // which joiner it is about has to keep saying so even after the record moves on.
    private async Task<string> NameOfAsync(
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.FirstName + " " + employee.LastName)
            .FirstOrDefaultAsync(cancellationToken)
        ?? "A new joiner";
}
