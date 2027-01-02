using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Offboarding;
using Motee.Application.Tenancy;
using Motee.Application.Workflows;
using Motee.Domain.Approvals;
using Motee.Domain.Employees;
using Motee.Domain.Offboarding;
using Motee.Domain.Tenants;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Offboarding;

internal sealed class OffboardingService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    ICurrentEmployee currentEmployee,
    Common.AccountDoor accounts,
    IApprovalService approvals,
    ExitWorkflow exitWorkflow,
    TimeProvider timeProvider) : IOffboardingService
{
    public async Task<PagedResult<OffboardingListItemDto>> ListAsync(
        OffboardingQuery query,
        CancellationToken cancellationToken = default)
    {
        IQueryable<OffboardingRecord> matching = Filter(query);

        int total = await matching.CountAsync(cancellationToken);

        List<OffboardingListItemDto> items = await matching
            .OrderByDescending(record => record.InitiatedAt)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .Select(record => new OffboardingListItemDto
            {
                Id = record.Id,
                EmployeeId = record.EmployeeId,
                // Read through from the employee rather than copied onto the record, so
                // a leaver who married between resigning and going is not filed under
                // the wrong name.
                EmployeeName = dbContext.Employees
                    .Where(employee => employee.Id == record.EmployeeId)
                    .Select(employee => employee.FirstName + " " + employee.LastName)
                    .FirstOrDefault() ?? "Unknown",
                Initials = dbContext.Employees
                    .Where(employee => employee.Id == record.EmployeeId)
                    .Select(employee =>
                        employee.FirstName.Substring(0, 1) + employee.LastName.Substring(0, 1))
                    .FirstOrDefault() ?? "?",
                JobTitle = dbContext.Employees
                    .Where(employee => employee.Id == record.EmployeeId)
                    .Select(employee => employee.JobTitle)
                    .FirstOrDefault(),
                Department = dbContext.Employees
                    .Where(employee => employee.Id == record.EmployeeId)
                    .SelectMany(employee => dbContext.Departments
                        .Where(department => department.Id == employee.DepartmentId)
                        .Select(department => department.Name))
                    .FirstOrDefault(),
                LastWorkingDate = record.LastWorkingDate,
                ExitReason = record.ExitReason,
                Status = record.Status,
                ClearanceCompleted = dbContext.OffboardingClearance
                    .Count(item => item.OffboardingRecordId == record.Id && item.Completed),
                ClearanceTotal = dbContext.OffboardingClearance
                    .Count(item => item.OffboardingRecordId == record.Id),

                // Filled after materialising: the lifecycle is a dictionary lookup and
                // has no SQL translation. Array.Empty rather than a collection
                // expression, which an expression tree cannot contain.
                AvailableActions = Array.Empty<OffboardingAction>(),
                ApprovalInstanceId = record.ApprovalInstanceId,
                ApprovalStatus = dbContext.ApprovalInstances
                    .Where(instance => instance.Id == record.ApprovalInstanceId)
                    .Select(instance => (ApprovalStatus?)instance.Status)
                    .FirstOrDefault(),
                ExitInterviewWouldRecommend = record.ExitInterviewWouldRecommend,
                ExitInterviewScheduledAt = record.ExitInterviewScheduledAt,
                ExitInterviewCompletedAt = record.ExitInterviewCompletedAt,
                RehireEligible = record.RehireEligible,
                InitiatedAt = record.InitiatedAt,
                RowVersion = EF.Property<uint>(record, "xmin").ToString(),
            })
            .ToListAsync(cancellationToken);

        Dictionary<Guid, HandoverSummaryDto> handovers = await HandoverSummariesAsync(
            [.. items.Select(item => item.Id)], cancellationToken);

        return new PagedResult<OffboardingListItemDto>
        {
            Items = [.. items.Select(item => item with
            {
                AvailableActions = OffboardingLifecycle.AvailableFrom(
                    item.Status, Running(item.ApprovalStatus)),
                Handover = handovers.GetValueOrDefault(item.Id),
            })],
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    // The handover behind each of a page of exits, in one query rather than per row.
    //
    // Counts, not steps: fifty rows would otherwise be two hundred and fifty step reads
    // to draw fifty badges. A record with no handover is simply absent from the result,
    // and absent reads as "not required" — which is the truth, because nobody has said
    // one is needed.
    private async Task<Dictionary<Guid, HandoverSummaryDto>> HandoverSummariesAsync(
        IReadOnlyCollection<Guid> recordIds,
        CancellationToken cancellationToken)
    {
        if (recordIds.Count == 0)
        {
            return [];
        }

        var rows = await dbContext.OffboardingHandovers
            .AsNoTracking()
            .Where(handover => recordIds.Contains(handover.OffboardingRecordId))
            .Select(handover => new
            {
                handover.OffboardingRecordId,
                handover.Required,
                handover.SuccessorEmployeeId,
                handover.CompletedAt,
                Total = dbContext.OffboardingHandoverSteps
                    .Count(step => step.HandoverId == handover.Id),
                Done = dbContext.OffboardingHandoverSteps
                    .Count(step => step.HandoverId == handover.Id && step.Completed),
            })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            row => row.OffboardingRecordId,
            row => new HandoverSummaryDto
            {
                Required = row.Required,
                StepsCompleted = row.Done,
                StepsTotal = row.Total,
                SuccessorEmployeeId = row.SuccessorEmployeeId,
                CompletedAt = row.CompletedAt,
                BlocksCompletion = Handovers.Blocks(row.Required, row.Done, row.Total),
            });
    }

    public async Task<OffboardingDto?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // The version comes back with the record rather than off the entity: this read
        // is untracked, and a shadow property has nowhere to live on an untracked
        // instance.
        var row = await dbContext.OffboardingRecords
            .AsNoTracking()
            .Where(candidate => candidate.Id == id)
            .Select(candidate => new
            {
                Record = candidate,
                RowVersion = EF.Property<uint>(candidate, "xmin"),
            })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? null : await ProjectAsync(row.Record, row.RowVersion, cancellationToken);
    }

    public async Task<MyOffboardingDto?> MineAsync(CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid employeeId)
        {
            // No employee record, so no exit of their own. The owner is permanently here.
            return null;
        }

        // Newest first: somebody can leave, be reinstated and leave again, and the one
        // they care about is the current one.
        OffboardingRecord? record = await dbContext.OffboardingRecords
            .AsNoTracking()
            .Where(candidate => candidate.EmployeeId == employeeId)
            .OrderByDescending(candidate => candidate.InitiatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (record is null)
        {
            return null;
        }

        List<MyClearanceItemDto> clearance = await dbContext.OffboardingClearance
            .AsNoTracking()
            .Where(item => item.OffboardingRecordId == record.Id)
            .OrderBy(item => item.Sequence)
            .Select(item => new MyClearanceItemDto
            {
                Id = item.Id,
                Label = item.Label,
                Department = item.Department,
                Sequence = item.Sequence,
                Completed = item.Completed,
                CompletedAt = item.CompletedAt,
            })
            .ToListAsync(cancellationToken);

        string? interviewer = record.ExitInterviewerEmployeeId is Guid interviewerId
            ? await dbContext.Employees
                .AsNoTracking()
                .Where(candidate => candidate.Id == interviewerId)
                .Select(candidate => candidate.FirstName + " " + candidate.LastName)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        return new MyOffboardingDto
        {
            Id = record.Id,
            Status = record.Status,
            ExitReason = record.ExitReason,
            LastWorkingDate = record.LastWorkingDate,
            Clearance = clearance,
            ExitInterviewScheduledAt = record.ExitInterviewScheduledAt,
            ExitInterviewerName = interviewer,
            ExitInterviewCompletedAt = record.ExitInterviewCompletedAt,
            ExitDocumentsGeneratedAt = record.ExitDocumentsGeneratedAt,
            SystemAccessRevokedAt = record.SystemAccessRevokedAt,
            InitiatedAt = record.InitiatedAt,
            CompletedAt = record.CompletedAt,
        };
    }

    public async Task<OffboardingStatsDto> StatsAsync(CancellationToken cancellationToken = default)
    {
        List<OffboardingRecord> records = await dbContext.OffboardingRecords
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // The number HR chases: still leaving, and something is outstanding.
        HashSet<Guid> withOutstanding = [.. await dbContext.OffboardingClearance
            .AsNoTracking()
            .Where(item => !item.Completed)
            .Select(item => item.OffboardingRecordId)
            .Distinct()
            .ToListAsync(cancellationToken)];

        return new OffboardingStatsDto
        {
            Total = records.Count,
            Pending = records.Count(record => record.Status == OffboardingStatus.Pending),
            InProgress = records.Count(record => record.Status == OffboardingStatus.InProgress),
            Completed = records.Count(record => record.Status == OffboardingStatus.Completed),
            ClearancePending = records.Count(record =>
                OffboardingLifecycle.IsOpen(record.Status) && withOutstanding.Contains(record.Id)),
        };
    }

    public async Task<OffboardingResult> InitiateAsync(
        InitiateOffboardingRequest request,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == request.EmployeeId, cancellationToken);

        if (employee is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.EmployeeNotFound);
        }

        // A second live record would give one person two exit dates and two checklists,
        // and payroll would have to guess which one to pay against.
        bool alreadyLeaving = await dbContext.OffboardingRecords
            .AnyAsync(
                record => record.EmployeeId == request.EmployeeId
                    && (record.Status == OffboardingStatus.Pending
                        || record.Status == OffboardingStatus.Approved
                        || record.Status == OffboardingStatus.InProgress),
                cancellationToken);

        if (alreadyLeaving)
        {
            return OffboardingResult.Failed(OffboardingOutcome.AlreadyOffboarding);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        OffboardingRecord created = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = request.EmployeeId,
            Status = OffboardingStatus.Pending,
            ExitReason = request.ExitReason,
            LastWorkingDate = request.LastWorkingDate,
            Notes = Trimmed(request.Notes),
            InitiatedByUserId = CurrentUser(),
            InitiatedAt = now,
            UpdatedAt = now,
        };

        // The company's own exit chain, where it has one — asked before anything is
        // written, so a chain that refuses leaves no exit record, no clearance checklist
        // and no change to the employee's status. Unwinding those three afterwards is the
        // alternative, and a half-deleted exit is worse than a refused one.
        //
        // The id is made here rather than by the database, so the chain can be raised
        // against the record before its row exists.
        ApprovalResult chain = await StartChainAsync(
            created, request.SignatureFileId, cancellationToken);

        if (!chain.Succeeded && ApprovalStartFailures.SubmitterCanFix(chain.Outcome))
        {
            return OffboardingResult.Failed(
                ApprovalStartFailures.NeedsSignature(chain.Outcome)
                    ? OffboardingOutcome.SignatureRequired
                    : OffboardingOutcome.CouldNotStartApproval,
                chain.Reason);
        }

        if (chain.Succeeded)
        {
            created.ApprovalInstanceId = chain.Approval!.Id;
        }

        dbContext.OffboardingRecords.Add(created);

        // The checklist exists from the start rather than on approval: HR begins
        // acknowledging the resignation before anybody has decided anything.
        for (int index = 0; index < DefaultClearance.Items.Count; index++)
        {
            (string label, string department) = DefaultClearance.Items[index];

            dbContext.OffboardingClearance.Add(new OffboardingClearanceItem
            {
                Id = Guid.NewGuid(),
                OffboardingRecordId = created.Id,
                Label = label,
                Department = department,
                Sequence = index,
            });
        }

        // The handover too, and with it the answer to "does this person hand over", taken
        // from the company's rule as it stands today. Created here rather than when
        // somebody first opens the handover tab so the decision belongs to the moment the
        // exit started — which is what was asked for — and so editing the rule next month
        // cannot put a gate in front of somebody whose last day is Friday.
        HandoverPolicy policy = await HandoverPolicyAsync(cancellationToken);

        (OffboardingHandover handover, List<OffboardingHandoverStep> handoverSteps) =
            NewHandover(created, policy.Applies(employee.JobTitle, employee.Grade), now);

        dbContext.OffboardingHandovers.Add(handover);
        dbContext.OffboardingHandoverSteps.AddRange(handoverSteps);

        // Notice served is a real change to their employment, visible on the employee
        // record rather than only inside this module.
        if (EmployeeLifecycle.CanMove(employee.Status, EmployeeStatus.Offboarding))
        {
            employee.Status = EmployeeStatus.Offboarding;
            employee.UpdatedAt = now;
        }

        // The workflow that used to fire here now waits for the exit to be approved — see
        // ExitWorkflow — so a resignation that is refused or withdrawn leaves no tasks
        // behind for a person who is staying.
        await dbContext.SaveChangesAsync(cancellationToken);

        return OffboardingResult.Ok((await GetAsync(created.Id, cancellationToken))!);
    }

    // Where no chain exists the record is left exactly as before: Pending, for HR to
    // accept through the module's own approve and disapprove endpoints. That is what the
    // offboarding screens already do, and a company that has not configured a chain must
    // not be stopped from recording a resignation — it is a fact that has already
    // happened, and the opposite of the salary rule on purpose.
    //
    // A chain that exists but cannot run is treated the same way. Somebody has resigned
    // whatever the workflow screen says, and an administrator is the only person who can
    // fix a step that resolves to nobody.
    //
    // The caller decides, because the one case that is not like the others is a
    // requirement the person initiating the exit can satisfy — a declaration the company
    // asked them to sign. That is theirs to fix, now, and letting the exit through on the
    // manual flow is the bypass the requirement exists to prevent.
    private async Task<ApprovalResult> StartChainAsync(
        OffboardingRecord record,
        Guid? signatureFileId,
        CancellationToken cancellationToken) =>
        await approvals.StartAsync(
            new StartApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.OffboardingClearance,
                SubjectType = OffboardingSubject.Type,
                SubjectId = record.Id,
                SubjectEmployeeId = record.EmployeeId,
                Title = "Exit approval",
                Summary = Describe(record),
                SignatureFileId = signatureFileId,
            },
            cancellationToken);

    // The reason and the last day, which is what an approver is actually being asked
    // about. Notes are left out: they are HR's working detail and an approval register is
    // read by people outside the conversation.
    private static string Describe(OffboardingRecord record) =>
        record.LastWorkingDate is DateOnly last
            ? $"{Humanise(record.ExitReason)} · last day {last:dd MMM yyyy}"
            : Humanise(record.ExitReason);

    private static string Humanise(ExitReason reason) => reason switch
    {
        ExitReason.Resignation => "Resignation",
        ExitReason.Termination => "Termination",
        ExitReason.Redundancy => "Redundancy",
        ExitReason.Retirement => "Retirement",
        ExitReason.ContractEnd => "End of contract",
        _ => "Exit",
    };

    public async Task<OffboardingResult> UpdateAsync(
        Guid id,
        UpdateOffboardingRequest request,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotFound);
        }

        if (RowVersions.Stale(request.RowVersion, RowVersions.Of(dbContext, record)))
        {
            return OffboardingResult.Failed(OffboardingOutcome.StaleVersion);
        }

        // A finished record is history. Editing the exit date of a departure that has
        // already happened rewrites what payroll acted on.
        if (OffboardingLifecycle.IsFinal(record.Status))
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotAllowed);
        }

        record.ExitReason = request.ExitReason;
        record.LastWorkingDate = request.LastWorkingDate;
        record.Notes = Trimmed(request.Notes);
        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return OffboardingResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    // Every state change goes through here. The lifecycle says whether the move is
    // legal; this applies what it means for the employee and the record.
    public async Task<OffboardingResult> ApplyAsync(
        Guid id,
        OffboardingAction action,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotFound);
        }

        if (OffboardingLifecycle.Next(record.Status, action) is not OffboardingStatus next)
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotAllowed);
        }

        // An exit refused without a reason is a decision nobody can defend later, and
        // the person it was refused for is entitled to know why.
        if (action == OffboardingAction.Disapprove && string.IsNullOrWhiteSpace(reason))
        {
            return OffboardingResult.Failed(OffboardingOutcome.ReasonRequired);
        }

        // One click past a chain the company deliberately built is the same as not having
        // built it, and it was how somebody approved an exit they had raised themselves.
        // Only the two decision actions: starting clearance, completing and reactivating
        // are the module's own work and have nothing to do with who decides.
        if (action is OffboardingAction.Approve or OffboardingAction.Disapprove
            && await ChainIsRunningAsync(record, cancellationToken))
        {
            return OffboardingResult.Failed(OffboardingOutcome.AwaitingApproval);
        }

        // C5 — the one gate this module adds that is not about the lifecycle.
        //
        // Only Complete, and only when the handover is marked required. Signing off an
        // exit while the steps are outstanding is the thing a handover exists to
        // prevent: the laptop coming back is what the clearance list checks, and this is
        // whether anybody else can do the job.
        //
        // Not applied to Reactivate, deliberately. Withdrawing notice must never be held
        // up by an unfinished handover — the whole point is that there is nothing left
        // to hand over.
        if (action == OffboardingAction.Complete
            && await HandoverBlocksAsync(record.Id, cancellationToken))
        {
            return OffboardingResult.Failed(OffboardingOutcome.HandoverIncomplete);
        }

        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == record.EmployeeId, cancellationToken);

        DateTimeOffset now = timeProvider.GetUtcNow();

        record.Status = next;
        record.UpdatedAt = now;

        switch (action)
        {
            case OffboardingAction.Approve:
                record.DecidedByUserId = CurrentUser();
                record.DecidedAt = now;
                record.DecisionReason = Trimmed(reason);
                break;

            case OffboardingAction.Disapprove:
                record.DecidedByUserId = CurrentUser();
                record.DecidedAt = now;
                record.DecisionReason = Trimmed(reason);

                // Turning an exit down means the person stays, so their row has to say
                // so. Without this they sat at Offboarding for good: on the leavers
                // list, out of the headcount, and shown as going by every screen that
                // reads the status rather than the exit record.
                OffboardingLifecycle.BackInPost(employee, now);

                // Idempotent, and cheap insurance: access is only cut from Approved or
                // InProgress, but a refusal recorded after a reinstated record was cut
                // must not leave somebody employed and locked out.
                await accounts.ReopenAsync(record.EmployeeId, cancellationToken);

                break;

            case OffboardingAction.Complete:
                record.CompletedAt = now;

                // The point of the whole record. They have gone: the employee is
                // inactive and the date they left is on their row, where payroll and
                // every report reads it from.
                if (employee is not null
                    && EmployeeLifecycle.CanMove(employee.Status, EmployeeStatus.Inactive))
                {
                    employee.Status = EmployeeStatus.Inactive;
                    employee.DateOfLeaving = record.LastWorkingDate;
                    employee.UpdatedAt = now;
                }

                // And the door closes. Outside the lifecycle guard above on purpose: an
                // employee row that cannot move to Inactive is a reason to look at the
                // record, never a reason to leave a leaver able to sign in.
                await accounts.CloseAsync(
                    record.EmployeeId, "Left the company.", cancellationToken);

                break;

            case OffboardingAction.Reactivate:
                record.ReactivatedAt = now;
                record.ReactivatedByUserId = CurrentUser();

                // They are staying. Back to Active from Offboarding, which the employee
                // lifecycle permits precisely because notice can be withdrawn.
                OffboardingLifecycle.BackInPost(employee, now);

                // If access was already cut, it comes back — otherwise withdrawing a
                // resignation leaves somebody employed and locked out.
                await accounts.ReopenAsync(record.EmployeeId, cancellationToken);

                // And the chain goes with them. Leaving it running would keep an exit in
                // the line manager's queue for somebody who has withdrawn their notice,
                // and a decision arriving afterwards would reopen a closed matter.
                await CancelChainAsync(
                    record, "The exit was withdrawn.", cancellationToken);

                break;

            case OffboardingAction.StartClearance:
            default:
                break;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // The exit work starts when the exit is agreed, not when it is recorded. After
        // the save, so a run cannot exist against a decision that failed to land, and
        // only on Approve: a refused or withdrawn exit leaves no tasks behind.
        //
        // This is the single-approval half. The chain's half is in
        // OffboardingApprovalObserver, which fires the same workflow when the last step
        // approves — the two routes to the same decision have to leave the same state.
        if (action == OffboardingAction.Approve)
        {
            await exitWorkflow.FireAsync(record, cancellationToken);
        }

        // They have gone, so anything waiting on them is waiting on nobody.
        //
        // After the save for a reason: whether somebody can still act is read from the
        // membership in the database, and the close above is not there until it is
        // committed. Asked before, every chain would decide the leaver was still fine.
        if (action == OffboardingAction.Complete)
        {
            await approvals.ReresolveAroundAsync(record.EmployeeId, cancellationToken);
        }

        return OffboardingResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    // Whether a chain is still deciding this exit. Read from the instance rather than
    // inferred from the record's own status, because a cancelled chain leaves the record
    // Pending and the module's own buttons have to work again from there.
    private async Task<bool> ChainIsRunningAsync(
        OffboardingRecord record,
        CancellationToken cancellationToken)
    {
        if (record.ApprovalInstanceId is not Guid instanceId)
        {
            return false;
        }

        return Running(await dbContext.ApprovalInstances
            .AsNoTracking()
            .Where(instance => instance.Id == instanceId)
            .Select(instance => (ApprovalStatus?)instance.Status)
            .FirstOrDefaultAsync(cancellationToken));
    }

    // Draft, InProgress and Returned all mean nobody has finished deciding. Null is a
    // record with no chain, or one whose instance the engine has since pruned — neither
    // is anybody waiting, so the module's own buttons answer for it.
    private static bool Running(ApprovalStatus? status) =>
        status is ApprovalStatus.Draft
            or ApprovalStatus.InProgress
            or ApprovalStatus.Returned;

    // Only a chain that is still running, so a settled one keeps its decision: cancelling
    // an approval that has already been answered would erase who answered it.
    //
    // The link is cleared either way. The record is no longer waiting on that chain, and
    // a stale id would keep the direct buttons refused for ever.
    private async Task CancelChainAsync(
        OffboardingRecord record,
        string reason,
        CancellationToken cancellationToken)
    {
        if (record.ApprovalInstanceId is not Guid instanceId)
        {
            return;
        }

        if (await ChainIsRunningAsync(record, cancellationToken))
        {
            await approvals.CancelAsync(instanceId, reason, cancellationToken);
        }

        record.ApprovalInstanceId = null;
    }

    public async Task<OffboardingResult> CompleteClearanceAsync(
        Guid id,
        Guid itemId,
        string? notes = null,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotFound);
        }

        OffboardingClearanceItem? item = await dbContext.OffboardingClearance
            .FirstOrDefaultAsync(
                candidate => candidate.Id == itemId && candidate.OffboardingRecordId == id,
                cancellationToken);

        if (item is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.ClearanceItemNotFound);
        }

        // Clearance on a refused or withdrawn exit is work nobody should be doing —
        // the person is staying.
        if (!OffboardingLifecycle.IsOpen(record.Status))
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotAllowed);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        item.Completed = true;
        item.CompletedAt = now;
        item.CompletedByUserId = CurrentUser();
        item.Notes = Trimmed(notes);

        // The first tick is what moves an approved exit into clearance. Done here rather
        // than expecting a caller to remember: a state nothing enters is a state that
        // does not exist.
        if (OffboardingLifecycle.Next(record.Status, OffboardingAction.StartClearance)
            is OffboardingStatus started)
        {
            record.Status = started;
        }

        record.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return OffboardingResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    public async Task<OffboardingResult> RevokeAccessAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotFound);
        }

        // Only once the exit is agreed. Cutting someone's access while their resignation
        // is still being decided is a decision taken by accident.
        if (record.Status is not (OffboardingStatus.Approved or OffboardingStatus.InProgress))
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotAllowed);
        }

        DateTimeOffset revokedAt = timeProvider.GetUtcNow();

        await accounts.CloseAsync(
            record.EmployeeId,
            "System access revoked during exit.",
            cancellationToken);

        record.SystemAccessRevokedAt = revokedAt;
        record.UpdatedAt = record.SystemAccessRevokedAt.Value;

        Tick(
            await StepAsync(id, DefaultClearance.RevokeSystemAccess, cancellationToken),
            revokedAt);

        await dbContext.SaveChangesAsync(cancellationToken);

        return OffboardingResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    public Task<OffboardingResult> ScheduleExitInterviewAsync(
        Guid id,
        DateTimeOffset scheduledAt,
        Guid? interviewerEmployeeId = null,
        CancellationToken cancellationToken = default) =>
        StampAsync(
            id,
            record =>
            {
                record.ExitInterviewScheduledAt = scheduledAt;

                // Only when one was named. A reschedule that does not mention the
                // interviewer keeps whoever was already holding it, rather than
                // quietly unassigning them.
                if (interviewerEmployeeId is Guid interviewer)
                {
                    record.ExitInterviewerEmployeeId = interviewer;
                }
            },
            cancellationToken);

    public async Task<OffboardingResult> CompleteExitInterviewAsync(
        Guid id,
        string? notes,
        bool? wouldRecommend = null,
        CancellationToken cancellationToken = default)
    {
        // Loaded tracked and before the stamp, so the tick and the record go down in
        // the one save: an interview recorded with its step left outstanding is the
        // state HR then has to chase.
        OffboardingClearanceItem? step = await StepAsync(
            id, DefaultClearance.ExitInterview, cancellationToken);

        return await StampAsync(
            id,
            record =>
            {
                record.ExitInterviewCompletedAt = timeProvider.GetUtcNow();
                record.ExitInterviewNotes = Trimmed(notes);

                // Only when an answer was given. Writing null over an answer recorded
                // earlier would lose it on a second save that happened to omit the
                // field.
                if (wouldRecommend is bool answer)
                {
                    record.ExitInterviewWouldRecommend = answer;
                }

                Tick(step, record.ExitInterviewCompletedAt.Value);
            },
            cancellationToken);
    }

    public Task<OffboardingResult> GenerateExitDocumentsAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        StampAsync(
            id,
            record => record.ExitDocumentsGeneratedAt = timeProvider.GetUtcNow(),
            cancellationToken);

    // Not through StampAsync, which refuses a final record. This is the one write that
    // belongs on a completed exit — nobody decides whether they would take somebody back
    // while the notice is still being processed — so going through the common path would
    // make the field unsettable at exactly the point it is asked for.
    public async Task<OffboardingResult> DecideRehireAsync(
        Guid id,
        RehireDecisionRequest request,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotFound);
        }

        // Refused where the person never went. A rehire decision against a withdrawn or
        // refused exit is a judgement about somebody still employed here, recorded on
        // their file where they cannot see it, and nothing in the product would ever
        // read it.
        if (!OffboardingLifecycle.IsOpen(record.Status)
            && record.Status != OffboardingStatus.Completed)
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotAllowed);
        }

        string? note = Trimmed(request.Note);

        if (request.Eligible == false && note is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.ReasonRequired);
        }

        record.RehireEligible = request.Eligible;
        record.RehireNote = note;

        // Cleared along with the answer, so a record back at "not decided" does not read
        // as decided by somebody last March.
        record.RehireDecidedByUserId = request.Eligible is null ? null : CurrentUser();
        record.RehireDecidedAt = request.Eligible is null ? null : timeProvider.GetUtcNow();
        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return OffboardingResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    public async Task<OffboardingOutcome> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return OffboardingOutcome.NotFound;
        }

        // A completed exit is the record of someone leaving. Removing it would erase
        // why they went and what was returned, which is the one thing this table is for.
        if (record.Status == OffboardingStatus.Completed)
        {
            return OffboardingOutcome.NotAllowed;
        }

        // Before the row goes, or the chain is left pointing at a record that no longer
        // exists and its approvers keep an exit in their queue that nobody can open.
        await CancelChainAsync(record, "The exit record was deleted.", cancellationToken);

        // And the employee comes back off notice. Deleting the only thing that said they
        // were leaving, while leaving their row at Offboarding, left a status nothing in
        // the system could explain and no screen could undo.
        if (OffboardingLifecycle.IsOpen(record.Status))
        {
            OffboardingLifecycle.BackInPost(
                await dbContext.Employees.FirstOrDefaultAsync(
                    candidate => candidate.Id == record.EmployeeId, cancellationToken),
                timeProvider.GetUtcNow());

            await accounts.ReopenAsync(record.EmployeeId, cancellationToken);
        }

        dbContext.OffboardingClearance.RemoveRange(
            dbContext.OffboardingClearance.Where(item => item.OffboardingRecordId == id));

        // The handover and its steps go with it. The steps hang off the handover rather
        // than off the record, so removing the record alone would leave them orphaned
        // behind a foreign key that no longer resolves.
        List<Guid> handoverIds = await dbContext.OffboardingHandovers
            .Where(handover => handover.OffboardingRecordId == id)
            .Select(handover => handover.Id)
            .ToListAsync(cancellationToken);

        dbContext.OffboardingHandoverSteps.RemoveRange(
            dbContext.OffboardingHandoverSteps
                .Where(step => handoverIds.Contains(step.HandoverId)));

        dbContext.OffboardingHandovers.RemoveRange(
            dbContext.OffboardingHandovers.Where(handover => handover.OffboardingRecordId == id));

        dbContext.OffboardingRecords.Remove(record);

        await dbContext.SaveChangesAsync(cancellationToken);

        return OffboardingOutcome.Succeeded;
    }

    // ── handover ────────────────────────────────────────────────────────────

    public async Task<HandoverDto?> HandoverAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return null;
        }

        return await DescribeHandoverAsync(
            await EnsureHandoverAsync(record, cancellationToken), cancellationToken);
    }

    public async Task<HandoverResult> UpdateHandoverAsync(
        Guid id,
        HandoverRequest request,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return HandoverResult.Failed(OffboardingOutcome.NotFound);
        }

        if (request.SuccessorEmployeeId is Guid successor)
        {
            if (successor == record.EmployeeId)
            {
                return HandoverResult.Failed(OffboardingOutcome.SuccessorIsTheLeaver);
            }

            if (!await dbContext.Employees
                .AnyAsync(employee => employee.Id == successor, cancellationToken))
            {
                return HandoverResult.Failed(OffboardingOutcome.SuccessorNotFound);
            }
        }

        OffboardingHandover handover = await EnsureHandoverAsync(record, cancellationToken);

        if (request.Required is bool required)
        {
            handover.Required = required;
        }

        // ClearSuccessor wins over an id sent beside it. Both at once is an incoherent
        // request and the clearing reading is the one that cannot be a leftover field.
        if (request.ClearSuccessor)
        {
            handover.SuccessorEmployeeId = null;
        }
        else if (request.SuccessorEmployeeId is Guid named)
        {
            handover.SuccessorEmployeeId = named;
        }

        if (request.Notes is not null)
        {
            handover.Notes = Trimmed(request.Notes);
        }

        handover.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return HandoverResult.Ok(await DescribeHandoverAsync(handover, cancellationToken));
    }

    public async Task<HandoverResult> SetHandoverStepAsync(
        Guid id,
        Guid stepId,
        bool completed,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return HandoverResult.Failed(OffboardingOutcome.NotFound);
        }

        OffboardingHandover handover = await EnsureHandoverAsync(record, cancellationToken);

        OffboardingHandoverStep? step = await dbContext.OffboardingHandoverSteps
            .FirstOrDefaultAsync(
                candidate => candidate.Id == stepId && candidate.HandoverId == handover.Id,
                cancellationToken);

        if (step is null)
        {
            return HandoverResult.Failed(OffboardingOutcome.HandoverStepNotFound);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        step.Completed = completed;
        step.CompletedAt = completed ? now : null;
        step.CompletedByUserId = completed ? CurrentUser() : null;

        List<OffboardingHandoverStep> steps = await StepsAsync(handover.Id, cancellationToken);

        // Kept in step with the steps rather than set once and left. A handover that
        // reported itself complete after somebody unticked a step would be a third
        // opinion on the same question.
        handover.CompletedAt = steps.TrueForAll(candidate => candidate.Completed) ? now : null;
        handover.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return HandoverResult.Ok(await DescribeHandoverAsync(handover, cancellationToken));
    }

    // Created on first touch, with the five standard steps.
    //
    // One creation path rather than two: seeding it at InitiateAsync as well would mean
    // exits opened before this existed never got one, and a second place for the list of
    // steps to live.
    private async Task<OffboardingHandover> EnsureHandoverAsync(
        OffboardingRecord record,
        CancellationToken cancellationToken)
    {
        OffboardingHandover? existing = await dbContext.OffboardingHandovers
            .FirstOrDefaultAsync(
                handover => handover.OffboardingRecordId == record.Id, cancellationToken);

        if (existing is not null)
        {
            return existing;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // An exit opened before handovers existed, or before the rule did. Asked of the
        // rule as it stands, because the alternative is to leave it off for ever on every
        // exit already in the register — and these are the exits the company is working
        // right now.
        HandoverPolicy policy = await HandoverPolicyAsync(cancellationToken);

        (string? jobTitle, string? grade) = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == record.EmployeeId)
            .Select(employee => new Role(employee.JobTitle, employee.Grade))
            .FirstOrDefaultAsync(cancellationToken) is Role role
                ? (role.JobTitle, role.Grade)
                : (null, null);

        (OffboardingHandover created, List<OffboardingHandoverStep> steps) =
            NewHandover(record, policy.Applies(jobTitle, grade), now);

        dbContext.OffboardingHandovers.Add(created);
        dbContext.OffboardingHandoverSteps.AddRange(steps);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);

            return created;
        }
        catch (DbUpdateException)
        {
            // Two requests opened the tab at once and the unique index on the record
            // settled it. The loser throws its own rows away and uses the winner's,
            // because the caller asked for the handover, not for a new one. Anything
            // else — a real failure — leaves nothing to find and rethrows.
            dbContext.Entry(created).State = EntityState.Detached;

            foreach (OffboardingHandoverStep step in steps)
            {
                dbContext.Entry(step).State = EntityState.Detached;
            }

            OffboardingHandover? winner = await dbContext.OffboardingHandovers
                .FirstOrDefaultAsync(
                    handover => handover.OffboardingRecordId == record.Id, cancellationToken);

            if (winner is null)
            {
                throw;
            }

            return winner;
        }
    }

    // One shape for the handover, built both when an exit starts and when an older exit
    // turns out not to have one. Two copies of the step list is how they come to disagree.
    private static (OffboardingHandover Handover, List<OffboardingHandoverStep> Steps)
        NewHandover(OffboardingRecord record, bool required, DateTimeOffset now)
    {
        OffboardingHandover handover = new()
        {
            Id = Guid.NewGuid(),
            TenantId = record.TenantId,
            OffboardingRecordId = record.Id,
            Required = required,
            CreatedAt = now,
            UpdatedAt = now,
        };

        return (handover,
        [
            .. Handovers.Standard.Select((label, index) => new OffboardingHandoverStep
            {
                Id = Guid.NewGuid(),
                TenantId = record.TenantId,
                HandoverId = handover.Id,
                Label = label,
                Sequence = index,
            }),
        ]);
    }

    // The company's rule about who hands over.
    //
    // The whole Settings object, not a property of it: it is jsonb behind a value
    // converter and opaque to the query translator, so selecting a field of it comes back
    // empty. And scoped by tenant id, because tenants are not themselves tenant-filtered.
    private async Task<HandoverPolicy> HandoverPolicyAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return new HandoverPolicy();
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return settings?.HandoverPolicy ?? new HandoverPolicy();
    }

    private sealed record Role(string? JobTitle, string? Grade);

    private Task<List<OffboardingHandoverStep>> StepsAsync(
        Guid handoverId,
        CancellationToken cancellationToken) =>
        dbContext.OffboardingHandoverSteps
            .Where(step => step.HandoverId == handoverId)
            .OrderBy(step => step.Sequence)
            .ToListAsync(cancellationToken);

    private async Task<HandoverDto> DescribeHandoverAsync(
        OffboardingHandover handover,
        CancellationToken cancellationToken)
    {
        List<OffboardingHandoverStep> steps = await StepsAsync(handover.Id, cancellationToken);

        List<Guid> actors = [.. steps.Select(step => step.CompletedByUserId).OfType<Guid>().Distinct()];

        Dictionary<Guid, string> names = actors.Count == 0
            ? []
            : await dbContext.Users
                .AsNoTracking()
                .Where(user => actors.Contains(user.Id))
                .ToDictionaryAsync(
                    user => user.Id,
                    user => (user.FirstName + " " + user.LastName).Trim(),
                    cancellationToken);

        return new HandoverDto
        {
            Id = handover.Id,
            Required = handover.Required,
            SuccessorEmployeeId = handover.SuccessorEmployeeId,
            SuccessorName = handover.SuccessorEmployeeId is Guid successor
                ? await dbContext.Employees
                    .AsNoTracking()
                    .Where(employee => employee.Id == successor)
                    .Select(employee => (employee.FirstName + " " + employee.LastName).Trim())
                    .FirstOrDefaultAsync(cancellationToken)
                : null,
            Notes = handover.Notes,
            Steps =
            [
                .. steps.Select(step => new HandoverStepDto
                {
                    Id = step.Id,
                    Label = step.Label,
                    Sequence = step.Sequence,
                    Completed = step.Completed,
                    CompletedAt = step.CompletedAt,
                    CompletedBy = step.CompletedByUserId is Guid actor
                        ? names.GetValueOrDefault(actor)
                        : null,
                }),
            ],
            CompletedAt = handover.CompletedAt,
            BlocksCompletion = Handovers.Blocks(handover, steps),
        };
    }

    // Whether the handover stands in the way of signing this exit off. A record with no
    // handover at all does not block: nobody has said one is required.
    private async Task<bool> HandoverBlocksAsync(
        Guid recordId,
        CancellationToken cancellationToken)
    {
        OffboardingHandover? handover = await dbContext.OffboardingHandovers
            .AsNoTracking()
            .FirstOrDefaultAsync(
                candidate => candidate.OffboardingRecordId == recordId, cancellationToken);

        return handover is not null
            && Handovers.Blocks(handover, await StepsAsync(handover.Id, cancellationToken));
    }

    private async Task<OffboardingResult> StampAsync(
        Guid id,
        Action<OffboardingRecord> apply,
        CancellationToken cancellationToken)
    {
        OffboardingRecord? record = await FindAsync(id, cancellationToken);

        if (record is null)
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotFound);
        }

        if (OffboardingLifecycle.IsFinal(record.Status))
        {
            return OffboardingResult.Failed(OffboardingOutcome.NotAllowed);
        }

        apply(record);
        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return OffboardingResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    // A checklist step a stamp is about to satisfy, or null when this tenant has no
    // such step: the list is meant to become tenant-editable, so a renamed or deleted
    // step must leave the stamp itself working.
    private Task<OffboardingClearanceItem?> StepAsync(
        Guid recordId,
        string label,
        CancellationToken cancellationToken) =>
        dbContext.OffboardingClearance
            .FirstOrDefaultAsync(
                candidate => candidate.OffboardingRecordId == recordId
                    && candidate.Label == label
                    && !candidate.Completed,
                cancellationToken);

    private void Tick(OffboardingClearanceItem? step, DateTimeOffset at)
    {
        if (step is null)
        {
            return;
        }

        step.Completed = true;
        step.CompletedAt = at;
        step.CompletedByUserId = CurrentUser();
    }

    private Task<OffboardingRecord?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.OffboardingRecords
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

    private IQueryable<OffboardingRecord> Filter(OffboardingQuery query)
    {
        IQueryable<OffboardingRecord> matching = dbContext.OffboardingRecords.AsNoTracking();

        if (query.Status is OffboardingStatus status)
        {
            matching = matching.Where(record => record.Status == status);
        }

        if (query.Statuses is { Count: > 0 } statuses)
        {
            matching = matching.Where(record => statuses.Contains(record.Status));
        }

        if (query.Reason is ExitReason reason)
        {
            matching = matching.Where(record => record.ExitReason == reason);
        }

        if (query.WouldRecommend is bool recommends)
        {
            matching = matching.Where(record =>
                record.ExitInterviewWouldRecommend == recommends);
        }

        if (query.RehireEligible is bool rehireable)
        {
            matching = matching.Where(record => record.RehireEligible == rehireable);
        }

        if (query.EmployeeId is Guid employeeId)
        {
            matching = matching.Where(record => record.EmployeeId == employeeId);
        }

        if (query.DepartmentId is Guid departmentId)
        {
            matching = matching.Where(record => dbContext.Employees
                .Any(employee => employee.Id == record.EmployeeId
                    && employee.DepartmentId == departmentId));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string pattern = $"%{Escape(query.Search.Trim())}%";

            matching = matching.Where(record => dbContext.Employees
                .Any(employee => employee.Id == record.EmployeeId
                    && (EF.Functions.ILike(employee.FirstName, pattern, @"\")
                        || EF.Functions.ILike(employee.LastName, pattern, @"\")
                        || EF.Functions.ILike(employee.Email, pattern, @"\"))));
        }

        return matching;
    }

    // The interviewer's name, for the one line a screen shows. A separate read
    // because they are deliberately not the leaver's own manager, so none of the
    // employees already loaded here is them.
    private async Task<string?> NameOfAsync(Guid employeeId, CancellationToken cancellationToken) =>
        await dbContext.Employees
            .AsNoTracking()
            .Where(candidate => candidate.Id == employeeId)
            .Select(candidate => candidate.FirstName + " " + candidate.LastName)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<OffboardingDto> ProjectAsync(
        OffboardingRecord record,
        uint rowVersion,
        CancellationToken cancellationToken)
    {
        List<ClearanceItemDto> clearance = await dbContext.OffboardingClearance
            .AsNoTracking()
            .Where(item => item.OffboardingRecordId == record.Id)
            .OrderBy(item => item.Sequence)
            .Select(item => new ClearanceItemDto
            {
                Id = item.Id,
                Label = item.Label,
                Department = item.Department,
                Sequence = item.Sequence,
                Completed = item.Completed,
                CompletedAt = item.CompletedAt,
                CompletedByUserId = item.CompletedByUserId,
                Notes = item.Notes,
            })
            .ToListAsync(cancellationToken);

        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == record.EmployeeId, cancellationToken);

        string? department = employee?.DepartmentId is Guid departmentId
            ? await dbContext.Departments
                .AsNoTracking()
                .Where(candidate => candidate.Id == departmentId)
                .Select(candidate => candidate.Name)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        ApprovalStatus? approval = record.ApprovalInstanceId is Guid approvalId
            ? await dbContext.ApprovalInstances
                .AsNoTracking()
                .Where(instance => instance.Id == approvalId)
                .Select(instance => (ApprovalStatus?)instance.Status)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        return new OffboardingDto
        {
            Id = record.Id,
            EmployeeId = record.EmployeeId,
            EmployeeName = employee is null ? "Unknown" : $"{employee.FirstName} {employee.LastName}",
            Initials = employee is null
                ? "?"
                : $"{employee.FirstName[..1]}{employee.LastName[..1]}",
            JobTitle = employee?.JobTitle,
            Department = department,
            Status = record.Status,
            ExitReason = record.ExitReason,
            LastWorkingDate = record.LastWorkingDate,
            Notes = record.Notes,
            Clearance = clearance,
            AvailableActions = OffboardingLifecycle.AvailableFrom(
                record.Status, Running(approval)),
            InitiatedByUserId = record.InitiatedByUserId,
            InitiatedAt = record.InitiatedAt,
            DecidedByUserId = record.DecidedByUserId,
            DecidedAt = record.DecidedAt,
            DecisionReason = record.DecisionReason,
            ApprovalInstanceId = record.ApprovalInstanceId,

            // Read live rather than mirrored onto the record. A screen asking "is this
            // still being decided" is asking about the chain, and a copy here would be
            // one more thing that can disagree with the engine.
            ApprovalStatus = approval,
            CompletedAt = record.CompletedAt,
            ReactivatedAt = record.ReactivatedAt,
            SystemAccessRevokedAt = record.SystemAccessRevokedAt,
            ExitInterviewScheduledAt = record.ExitInterviewScheduledAt,
            ExitInterviewerEmployeeId = record.ExitInterviewerEmployeeId,
            ExitInterviewerName = record.ExitInterviewerEmployeeId is Guid interviewer
                ? await NameOfAsync(interviewer, cancellationToken)
                : null,
            ExitInterviewCompletedAt = record.ExitInterviewCompletedAt,
            ExitInterviewNotes = record.ExitInterviewNotes,
            ExitInterviewWouldRecommend = record.ExitInterviewWouldRecommend,
            ExitDocumentsGeneratedAt = record.ExitDocumentsGeneratedAt,
            RehireEligible = record.RehireEligible,
            RehireNote = record.RehireNote,
            RehireDecidedByUserId = record.RehireDecidedByUserId,
            RehireDecidedAt = record.RehireDecidedAt,

            // Read rather than created here. Every action response comes through this
            // projection, so materialising a handover would mean approving an exit
            // created one — and then every exit would have a handover whether anybody
            // wanted one or not.
            Handover = (await HandoverSummariesAsync([record.Id], cancellationToken))
                .GetValueOrDefault(record.Id),
            RowVersion = RowVersions.Format(rowVersion),
        };
    }

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Escape(string value) => value
        .Replace(@"\", @"\\", StringComparison.Ordinal)
        .Replace("%", @"\%", StringComparison.Ordinal)
        .Replace("_", @"\_", StringComparison.Ordinal);
}
