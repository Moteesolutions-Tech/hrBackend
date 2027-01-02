using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Files;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Approvals;

internal sealed class ApprovalService(
    MoteeDbContext dbContext,
    IApproverResolution resolution,
    ApprovalAttachmentLinker attachmentLinks,
    IEnumerable<IApprovalObserver> observers,

    // The bell. Every move of a chain is the engine's doing, so telling the person it has
    // moved on to is the engine's job too — see ApprovalNotices for why this is not eight
    // copies in eight modules.
    ApprovalNotices notices,
    IRequestContext requestContext,

    // For intake only: an intake request is about the person raising it, which is what
    // the positional resolvers need — "their line manager", "the head of their
    // department". A module-driven chain passes its own subject instead.
    ICurrentEmployee currentEmployee,
    Application.Tenancy.ICurrentTenant currentTenant,
    Authorization.EmployeeReach reach,
    TimeProvider timeProvider) : IApprovalService
{
    public async Task<ApprovalResult> StartAsync(
        StartApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        ApprovalTemplate? template = request.TemplateId is Guid templateId
            ? await dbContext.ApprovalTemplates
                .FirstOrDefaultAsync(candidate => candidate.Id == templateId, cancellationToken)
            : await dbContext.ApprovalTemplates
                .Where(candidate => candidate.DocumentType == request.DocumentType
                    && candidate.IsDefault
                    && candidate.IsActive)
                .FirstOrDefaultAsync(cancellationToken);

        if (template is null)
        {
            return ApprovalResult.Failed(ApprovalOutcome.TemplateNotFound);
        }

        List<ApprovalTemplateStep> steps = await dbContext.ApprovalTemplateSteps
            .AsNoTracking()
            .Where(step => step.TemplateId == template.Id)
            .OrderBy(step => step.Sequence)
            .ToListAsync(cancellationToken);

        // A chain with no steps approves nothing and waits for nobody. Better to refuse
        // than to create an instance that is complete the instant it exists.
        if (steps.Count == 0)
        {
            return ApprovalResult.Failed(ApprovalOutcome.Unstartable);
        }

        // Checked before anything is built. A chain that insists on a fit note should
        // refuse while the person who has it is still at the keyboard, not leave an
        // approver to discover the gap days later.
        if (AttachmentProblem(template.Attachments, request.FileIds) is ApprovalOutcome problem)
        {
            return ApprovalResult.Failed(problem, template.Attachments.Note);
        }

        // And the declaration, for the same reason and at the same moment.
        if (await SignatureProblemAsync(
                template.Signatures, request.SignatureFileId, cancellationToken)
            is ApprovalOutcome signatureProblem)
        {
            return ApprovalResult.Failed(
                signatureProblem,
                signatureProblem == ApprovalOutcome.SubmitterSignatureRequired
                    ? "This request has to be signed before it can be submitted."
                    : null);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        ApprovalInstance instance = new()
        {
            Id = Guid.NewGuid(),
            TemplateId = template.Id,
            DocumentType = template.DocumentType,
            SubjectType = request.SubjectType,
            // An intake request is its own subject: Guid.Empty arrives from RaiseAsync
            // because the id does not exist until the row does, and is filled in below.
            // The engine insists every instance has a subject, and for a request with no
            // module behind it the approval *is* the record.
            SubjectId = request.SubjectId,
            SubjectEmployeeId = request.SubjectEmployeeId,

            // Carried opaquely, trimmed only. The engine never parses these; they are
            // the starting module's own words for what the request is.
            Title = Trimmed(request.Title),
            Summary = Trimmed(request.Summary),
            IntakeValues = request.IntakeValues,
            Status = ApprovalStatus.InProgress,
            SubmittedByUserId = CurrentUser(),

            // Snapshotted like the steps: a company turning the requirement on next month
            // must not make a request raised honestly without one read as incomplete.
            RequiresSubmitterSignature = template.Signatures.SubmitterSigns,
            SubmitterSignatureFileId = request.SignatureFileId,
            SubmittedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // An intake request is its own subject. Done here rather than by the caller
        // because the id is this method's to mint, and a row whose subject pointed at
        // Guid.Empty would claim to be about something that cannot exist.
        if (instance.SubjectType == ApprovalIntake.SubjectType)
        {
            instance.SubjectId = instance.Id;
        }

        dbContext.ApprovalInstances.Add(instance);

        await BuildStepsAsync(instance, steps, template.Signatures, cancellationToken);

        // A chain with nobody behind any of its pending steps can never move. Letting it
        // start would produce an approval that sits for ever with nobody able to act,
        // while the module that asked was told it succeeded — so the stall would only
        // surface when somebody noticed an ageing queue. Refusing says so at the one
        // moment there is still a person present to fix it.
        if (Unstartable(instance) is ApprovalStepInstance blocked)
        {
            Discard(instance);

            return ApprovalResult.Failed(ApprovalOutcome.Unstartable, blocked.SkippedReason);
        }

        if (!await AttachAsync(instance, request.FileIds, now, cancellationToken))
        {
            // A file id that is not an approval attachment belonging to this tenant.
            // Refused rather than dropped: silently discarding what somebody attached is
            // how a fit note goes missing and nobody finds out until the appeal.
            Discard(instance);

            return ApprovalResult.Failed(ApprovalOutcome.AttachmentNotAllowed);
        }

        // Every step resolved to nobody and none was required, so the whole chain is
        // skippable. Approving it immediately is right — but silently creating a
        // "fully approved" record nobody touched would misrepresent it, so the events
        // below record each skip and the reason.
        await SettleAsync(instance, cancellationToken);

        Record(instance, ApprovalEventTypes.Submitted, null, null, now);

        await dbContext.SaveChangesAsync(cancellationToken);

        // Reading back the instance this call just created. Everything here is internal
        // machinery: whoever reached this line was already allowed to start it, and
        // narrowing again would turn a successful submission into an empty one.
        ApprovalDto started = (await GetAsync(instance.Id, Viewer.Everything, cancellationToken))!;

        // A chain that finished the moment it started still has to tell the module that
        // asked. Settling at submission happens when every step was skippable and nobody
        // could be found for any of them — which was rare until optional steps began
        // being skipped rather than handed to the owner, and is now the ordinary outcome
        // for a small company's leave request.
        //
        // Without this the only path that notified was DecideAsync, so the one case where
        // the answer is immediate was the one case nobody was told about: the approval
        // read Approved and the leave booking it was about stayed Pending for ever.
        if (started.Status != ApprovalStatus.InProgress)
        {
            await NotifyAsync(started, cancellationToken);
        }

        await notices.OnMovedAsync(started, cancellationToken: cancellationToken);

        return ApprovalResult.Ok(started);
    }

    public async Task<ApprovalDto?> GetAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        ApprovalInstance? instance = await dbContext.ApprovalInstances
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (instance is null || !await ReachesAsync(viewer, instance, cancellationToken))
        {
            return null;
        }

        return await ProjectAsync(instance, cancellationToken);
    }

    // Whether this viewer may read one approval.
    //
    // Not the employee-reach rule on its own, and this is the case that makes the
    // difference: an approval chain exists precisely so that somebody outside your team
    // can ask you to agree to something. Narrowing only by the subject would hide a
    // request from the very person being asked to decide it, and their queue would list
    // items they could not open.
    //
    // So three ways in, any one of which is enough: they raised it, they are asked to
    // decide it, or the person it is about is within their reach.
    private async Task<bool> ReachesAsync(
        Viewer viewer,
        ApprovalInstance instance,
        CancellationToken cancellationToken)
    {
        if (viewer.ReachesEveryone)
        {
            return true;
        }

        if (CurrentUser() is Guid actor)
        {
            // Their own request.
            if (instance.SubmittedByUserId == actor)
            {
                return true;
            }

            // Asked to decide it, on this step or an earlier one — an approver has to be
            // able to re-read what they already signed off.
            List<ApprovalStepInstance> steps = await dbContext.ApprovalStepInstances
                .AsNoTracking()
                .Where(step => step.InstanceId == instance.Id)
                .ToListAsync(cancellationToken);

            foreach (ApprovalStepInstance step in steps)
            {
                // No subject passed, deliberately. This decides who may *read* the
                // approval, and somebody who holds the level should be able to read a
                // request about themselves even though they may not decide it.
                if (await CanActAsync(step, actor, null, cancellationToken))
                {
                    return true;
                }
            }
        }

        // HR reading their own department's requests. An instance with no subject
        // employee and none of the above falls through to refused, which is the safe
        // way to be wrong.
        return instance.SubjectEmployeeId is Guid subject
            && await reach.ReachesAsync(viewer, subject, cancellationToken);
    }

    public async Task<IReadOnlyList<ApprovalDto>> ForSubjectAsync(
        string subjectType,
        Guid subjectId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        List<ApprovalInstance> all = await dbContext.ApprovalInstances
            .AsNoTracking()
            .Where(instance => instance.SubjectType == subjectType && instance.SubjectId == subjectId)
            .OrderByDescending(instance => instance.CreatedAt)
            .ToListAsync(cancellationToken);

        // Narrowed one at a time by the same three-way rule as reading one, because the
        // rule cannot be expressed as a filter: "is this viewer an approver on it"
        // depends on role membership read live. The set is one subject's approvals,
        // so it is small.
        List<ApprovalInstance> instances = [];

        foreach (ApprovalInstance candidate in all)
        {
            if (await ReachesAsync(viewer, candidate, cancellationToken))
            {
                instances.Add(candidate);
            }
        }

        List<ApprovalDto> results = [];

        foreach (ApprovalInstance instance in instances)
        {
            results.Add(await ProjectAsync(instance, cancellationToken));
        }

        return results;
    }

    public async Task<IReadOnlyDictionary<Guid, ApprovalDto>> LatestForSubjectsAsync(
        string subjectType,
        IReadOnlyCollection<Guid> subjectIds,
        CancellationToken cancellationToken = default)
    {
        if (subjectIds.Count == 0)
        {
            return new Dictionary<Guid, ApprovalDto>();
        }

        // One row per subject, decided in the database rather than by fetching every
        // round and discarding all but the newest — a record returned and resubmitted
        // three times should not cost three times as much to display.
        List<ApprovalInstance> latest = await dbContext.ApprovalInstances
            .AsNoTracking()
            .Where(instance => instance.SubjectType == subjectType
                && subjectIds.Contains(instance.SubjectId))
            .GroupBy(instance => instance.SubjectId)
            .Select(group => group
                .OrderByDescending(instance => instance.CreatedAt)
                .First())
            .ToListAsync(cancellationToken);

        Dictionary<Guid, ApprovalDto> results = [];

        foreach (ApprovalInstance instance in latest)
        {
            results[instance.SubjectId] = await ProjectAsync(instance, cancellationToken);
        }

        return results;
    }

    public async Task<PagedResult<ApprovalDto>> MyQueueAsync(
        PagedQuery query,
        CancellationToken cancellationToken = default)
    {
        if (CurrentUser() is not Guid userId)
        {
            return Empty(query);
        }

        // The access levels this person currently holds, for the role steps below.
        // Evaluated as part of the query rather than fetched first, so the queue reflects
        // their levels as they are at the moment they open the screen.
        IQueryable<Guid> myRoles = dbContext.UserAccessLevels
            .Where(assignment => assignment.UserId == userId)
            .Join(
                dbContext.AccessLevels.Where(level => level.Status == AccessLevelStatus.Active),
                assignment => assignment.AccessLevelId,
                level => level.Id,
                (assignment, _) => assignment.AccessLevelId);

        // The owner catches a role step routed to a level nobody holds, so their queue has
        // to show it — a fallback they cannot see is one they will never act on, and the
        // request stalls exactly as it would have without it. Both halves of the condition
        // are the ones ApproverResolution.StandsInForAsync decides by, which is what keeps
        // the queue and the decision from disagreeing.
        // Owner of this company. The account-level flag would have put an unrelated
        // company's owner into this queue on the strength of their own company.
        bool amOwner = await dbContext.TenantMemberships
            .AsNoTracking()
            .AnyAsync(
                membership => membership.UserId == userId
                    && membership.TenantId == currentTenant.TenantId
                    && membership.IsOwner
                    && membership.Status == Domain.Tenants.MembershipStatus.Active,
                cancellationToken);

        // The assignments that count, for the owner clause below. The rows rather than a
        // list of levels, because "held by nobody" is not the question any more: a level
        // whose only holder is the person the request is about has nobody who can answer
        // for *this* request, and the owner has to see that one too.
        IQueryable<Domain.Authorization.UserAccessLevel> eligible =
            Common.AccessLevelHolders.Eligible(dbContext);

        // Waiting on this person right now: a pending step naming them, or naming a role
        // they hold, on a run that is still live.
        //
        // A role step shows up for everybody who can clear it. That is the point of a
        // queue — but it does mean the same item appears in several people's lists until
        // one of them acts, which is the behaviour the screen wants and the reason
        // deciding is guarded again at the moment of the decision.
        IQueryable<ApprovalInstance> waiting = dbContext.ApprovalInstances
            .AsNoTracking()
            .Where(instance => instance.Status == ApprovalStatus.InProgress
                && dbContext.ApprovalStepInstances.Any(step =>
                    step.InstanceId == instance.Id
                    && step.Status == ApprovalStepStatus.Pending
                    && (step.ResolvedUserId == userId
                        || (step.ResolvedRoleId != null
                            && (myRoles.Contains(step.ResolvedRoleId.Value)

                                // The owner stands in when nobody *else* can answer the
                                // level: the inner clause reads "this holder is not the
                                // person the request is about", so a level held only by
                                // the subject counts as empty here, exactly as
                                // ApproverResolution.StandsInForAsync treats it. The two
                                // have to agree or the owner is allowed to decide
                                // something that never appears in their queue.
                                || (amOwner && !eligible.Any(holder =>
                                    holder.AccessLevelId == step.ResolvedRoleId.Value
                                    && !dbContext.TenantMemberships.Any(membership =>
                                        membership.EmployeeId == instance.SubjectEmployeeId
                                        && membership.UserId == holder.UserId))))))
                    && step.Sequence == dbContext.ApprovalStepInstances
                        .Where(pending => pending.InstanceId == instance.Id
                            && pending.Status == ApprovalStepStatus.Pending)
                        .Min(pending => pending.Sequence)));

        // Their own requests are not theirs to act on, so they do not belong in the queue
        // that says what is. Refusing the decision alone would leave the item sitting
        // there looking actionable, with no way to clear it but asking a colleague to.
        //
        // The owner is exempt, which today costs nothing — they are forbidden an employee
        // record, so no request names them as its subject and there is nothing of theirs
        // to exclude. It is here to say which way this should go if that ever changes:
        // their own request can be genuinely theirs to decide, because where nobody else
        // holds the level the chain routes it back to them on purpose. DecideAsync is the
        // authority on whether any particular one qualifies.
        //
        // Their own intake requests are a different thing and are not caught here at all:
        // those carry no subject employee, and the clause below leaves them in.
        //
        // That null clause is load-bearing. A request with no subject employee has nobody
        // to be about, and `<>` alone would drop every one of them.
        if (!amOwner && await currentEmployee.IdAsync(cancellationToken) is Guid mine)
        {
            waiting = waiting.Where(instance => instance.SubjectEmployeeId == null
                || instance.SubjectEmployeeId != mine);
        }

        int total = await waiting.CountAsync(cancellationToken);

        List<ApprovalInstance> page = await waiting
            .OrderBy(instance => instance.SubmittedAt)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        List<ApprovalDto> items = [];

        foreach (ApprovalInstance instance in page)
        {
            items.Add(await ProjectAsync(instance, cancellationToken));
        }

        return new PagedResult<ApprovalDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<PagedResult<ApprovalDto>> ListAsync(
        ApprovalQuery query,
        CancellationToken cancellationToken = default)
    {
        IQueryable<ApprovalInstance> instances = dbContext.ApprovalInstances.AsNoTracking();

        if (query.Status is ApprovalStatus status)
        {
            instances = instances.Where(instance => instance.Status == status);
        }

        if (Trimmed(query.DocumentType) is string documentType)
        {
            instances = instances.Where(instance => instance.DocumentType == documentType);
        }

        if (query.SubjectEmployeeId is Guid subject)
        {
            instances = instances.Where(instance => instance.SubjectEmployeeId == subject);
        }

        // The engine records the account that submitted; the screen picks a person. One
        // employee can hold more than one account over time, so this matches on any
        // account carrying that employee id rather than resolving to a single user.
        if (query.RequesterEmployeeId is Guid requester)
        {
            instances = instances.Where(instance => dbContext.Users
                .Any(user => user.Id == instance.SubmittedByUserId
                    && dbContext.TenantMemberships.Any(membership =>
                        membership.UserId == user.Id
                        && membership.EmployeeId == requester)));
        }

        if (query.From is DateOnly from)
        {
            DateTimeOffset start = new(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

            instances = instances.Where(instance => instance.SubmittedAt >= start);
        }

        if (query.To is DateOnly to)
        {
            // Exclusive at the start of the following day, so the whole of the end date
            // counts. Comparing against midnight on `to` would drop everything submitted
            // during the last day of the range.
            DateTimeOffset end = new(
                to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

            instances = instances.Where(instance => instance.SubmittedAt < end);
        }

        return await PageAsync(instances, query, cancellationToken);
    }

    public async Task<PagedResult<ApprovalDto>> MineAsync(
        PagedQuery query,
        CancellationToken cancellationToken = default)
    {
        if (CurrentUser() is not Guid userId)
        {
            return Empty(query);
        }

        return await PageAsync(
            dbContext.ApprovalInstances
                .AsNoTracking()
                .Where(instance => instance.SubmittedByUserId == userId),
            query,
            cancellationToken);
    }

    // Newest first, which is the opposite of the queue's order and deliberately so: a
    // queue is worked oldest first, a register is read newest first because the question
    // is what just happened.
    //
    // Ordered by creation rather than submission, so a draft that has never been
    // submitted still has a place in the list instead of collecting at one end on a null.
    private async Task<PagedResult<ApprovalDto>> PageAsync(
        IQueryable<ApprovalInstance> instances,
        PagedQuery query,
        CancellationToken cancellationToken)
    {
        int total = await instances.CountAsync(cancellationToken);

        List<ApprovalInstance> page = await instances
            .OrderByDescending(instance => instance.CreatedAt)
            .ThenByDescending(instance => instance.Id)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        List<ApprovalDto> items = [];

        foreach (ApprovalInstance instance in page)
        {
            items.Add(await ProjectAsync(instance, cancellationToken));
        }

        return new PagedResult<ApprovalDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<ApprovalResult> DecideAsync(
        Guid id,
        ApprovalStepStatus decision,
        string? note = null,
        Guid? signatureFileId = null,
        CancellationToken cancellationToken = default)
    {
        ApprovalInstance? instance = await dbContext.ApprovalInstances
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (instance is null)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotFound);
        }

        ApprovalStepInstance? step = await CurrentStepAsync(instance.Id, cancellationToken);

        if (step is null || !ApprovalChainRules.CanDecide(step.Status, instance.Status))
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotAllowed);
        }

        if (CurrentUser() is not Guid actor)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotTheApprover);
        }

        // Nobody decides a request about themselves, whichever kind of step it is and
        // however they were reached.
        //
        // The resolvers already refuse to *route* a step to its own subject — a manager
        // recorded as their own manager, a department head's own onboarding — but a role
        // step is a queue rather than a person, and it was only narrowed when the subject
        // was the level's one holder. With two holders the subject's own request went
        // into a queue they were in, and they could clear it.
        //
        // Asked here rather than only at resolution because resolution answers "who may
        // act on this step" and this is "may this person act on this request". One is
        // about the chain and the other is about the decision, and the queue asks the
        // same question for the same reason.
        // An instance with no subject employee is the owner's own intake request — the
        // database forbids them an employee record, so there is no id to compare and
        // who submitted it is the only thing that says whose request it is.
        bool ownRequest = instance.SubjectEmployeeId is Guid subject
            ? await currentEmployee.IdAsync(cancellationToken) == subject
            : instance.SubmittedByUserId == actor;

        // With the one exception: an owner who is the last resort. A one-person company
        // has no second pair of eyes anywhere, and refusing them their own request leaves
        // them unable to approve anything at all.
        bool lastResort = ownRequest
            && await resolution.IsLastResortAsync(actor, step.ResolvedRoleId, cancellationToken);

        // Asked before the approver check below rather than after it. Both refuse the
        // subject of a request — the holder set excludes them too — but only this one can
        // say why, and "waiting on somebody else" sends them off to find out who.
        if (ownRequest && !lastResort)
        {
            return ApprovalResult.Failed(ApprovalOutcome.OwnRequest);
        }

        // Only the person it is waiting on, or — for a role step — anyone holding that
        // access level right now. Without this, anyone with the module permission could
        // approve anyone's step and the chain's order would describe nothing.
        //
        // Role membership is checked here rather than trusted from submission time, which
        // is what lets somebody who joined the team this morning clear this morning's
        // queue, and stops somebody who has left from clearing anything.
        if (!await CanActAsync(step, actor, instance.SubjectEmployeeId, cancellationToken))
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotTheApprover);
        }

        // Only on an approval. Refusing is not signed, and a signature stored against a
        // rejection would read as the reviewer having endorsed what they turned down.
        if (signatureFileId is Guid signature)
        {
            if (decision != ApprovalStepStatus.Approved)
            {
                return ApprovalResult.Failed(
                    ApprovalOutcome.NotAllowed,
                    "A signature belongs on an approval, not on a refusal.");
            }

            if (!await IsSignatureAsync(signature, cancellationToken))
            {
                return ApprovalResult.Failed(ApprovalOutcome.AttachmentNotAllowed);
            }
        }

        // A step that asks to be signed cannot be approved without one. Only on an
        // approval: a rejection is not signed, so requiring a signature to refuse
        // something would leave an unsignable step with no way out.
        if (step.RequiresSignature
            && decision == ApprovalStepStatus.Approved
            && signatureFileId is null)
        {
            return ApprovalResult.Failed(
                ApprovalOutcome.SignatureRequired,
                "This step has to be signed before it can be approved.");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        step.Status = decision;
        step.DecidedByUserId = CurrentUser();
        step.DecidedAt = now;
        step.Note = Trimmed(note);
        step.SignatureFileId = signatureFileId;

        Record(instance, EventFor(decision), step.Sequence, Trimmed(note), now);

        if (lastResort)
        {
            Record(
                instance,
                ApprovalEventTypes.DecidedOwn,
                step.Sequence,
                "Decided by the account owner on their own request, because nobody else "
                + "could act on this step.",
                now);
        }

        bool isLast = !await dbContext.ApprovalStepInstances
            .AnyAsync(
                other => other.InstanceId == instance.Id
                    && other.Sequence > step.Sequence
                    && other.Status == ApprovalStepStatus.Pending,
                cancellationToken);

        if (ApprovalChainRules.Outcome(decision, isLast) is ApprovalStatus outcome)
        {
            instance.Status = outcome;
            instance.DecidedAt = now;
        }
        else
        {
            // The chain is moving on, so ask again about any step that had nobody when it
            // was submitted. A department head appointed while the manager was still
            // deciding should be found now, rather than the chain reaching that step and
            // stopping dead against a gap that has already been filled.
            await ReresolvePendingAsync(instance, cancellationToken);

            // Then clear anything that is now only waiting on somebody who has already
            // decided it once. Re-resolution first, so a step that just acquired a
            // second possible approver is not carried past them.
            await AlreadyDecidedAsync(instance, now, cancellationToken);
        }

        instance.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        // A read-back of the row this call just decided.
        ApprovalDto decided = (await GetAsync(id, Viewer.Everything, cancellationToken))!;

        await NotifyAsync(decided, cancellationToken);
        await notices.OnMovedAsync(decided, cancellationToken: cancellationToken);

        return ApprovalResult.Ok(decided);
    }

    // Carries the chain past a step whose only possible approver has already approved an
    // earlier one in this round.
    //
    // A small company is one person wearing several hats: the line manager is often the
    // only HR Admin, and a "line manager, then HR review" chain asked them the same
    // question twice because each step resolved on its own and nothing read the decisions
    // behind it. The second click told nobody anything.
    //
    // Deliberately narrow:
    //
    //   - Only when *one* person can act. A role step with two holders is a genuine queue
    //     and the second holder is a real second pair of eyes, so it waits.
    //   - Never past a step that asks for a signature. The point of one is a record that
    //     somebody put their name to this step, and inheriting it from another step is
    //     exactly the record it is not.
    //   - It stops at the first step it cannot carry, rather than skipping ahead to later
    //     ones — the order of a chain means something.
    //
    // Recorded on the step and in the history, because a step that completed with nobody
    // clicking anything has to say why it did.
    private async Task AlreadyDecidedAsync(
        ApprovalInstance instance,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<ApprovalStepInstance> steps = await dbContext.ApprovalStepInstances
            .Where(step => step.InstanceId == instance.Id)
            .OrderBy(step => step.Sequence)
            .ToListAsync(cancellationToken);

        // Who has already approved, and on which step. Only this round: a resubmission
        // resets its steps to Pending and clears who decided them, so anything still
        // carrying a decision was decided since.
        Dictionary<Guid, int> approvedBy = [];

        foreach (ApprovalStepInstance done in steps
            .Where(step => step.Status == ApprovalStepStatus.Approved
                && step.DecidedByUserId is not null))
        {
            approvedBy.TryAdd(done.DecidedByUserId!.Value, done.Sequence);
        }

        if (approvedBy.Count == 0)
        {
            return;
        }

        foreach (ApprovalStepInstance pending in steps
            .Where(step => step.Status == ApprovalStepStatus.Pending))
        {
            if (pending.RequiresSignature)
            {
                return;
            }

            if (await OnlyApproverAsync(pending, instance.SubjectEmployeeId, cancellationToken)
                is not Guid only
                || !approvedBy.TryGetValue(only, out int earlier))
            {
                return;
            }

            pending.Status = ApprovalStepStatus.Approved;
            pending.DecidedByUserId = only;
            pending.DecidedAt = now;
            pending.Note = $"Already approved at step {earlier + 1}.";

            Record(
                instance,
                ApprovalEventTypes.AlreadyDecided,
                pending.Sequence,
                $"Completed automatically: the only person who could act on this step "
                + $"approved step {earlier + 1} of the same request.",
                now);
        }

        // Nothing left to ask, so the run is over. Worked out from the list above rather
        // than by asking the database, which has not been saved yet and would still call
        // these steps pending.
        if (steps.TrueForAll(step => step.Status != ApprovalStepStatus.Pending))
        {
            instance.Status = ApprovalStatus.Approved;
            instance.DecidedAt = now;
        }
    }

    // The one account that can act on this step, or null when it is nobody or more than
    // one. More than one is the ordinary case for a role step and is why this is not
    // simply "whoever it resolved to".
    private async Task<Guid?> OnlyApproverAsync(
        ApprovalStepInstance step,
        Guid? subjectEmployeeId,
        CancellationToken cancellationToken)
    {
        if (step.ResolvedUserId is Guid named)
        {
            return named;
        }

        if (step.ResolvedRoleId is not Guid roleId)
        {
            return null;
        }

        IReadOnlyList<Guid> holders = await resolution.HoldersAsync(
            roleId, subjectEmployeeId, cancellationToken);

        return holders.Count == 1 ? holders[0] : null;
    }

    // Tells whichever module owns this subject that its chain has moved. After the save,
    // never inside it: an observer that threw mid-transaction would roll back a decision
    // somebody had legitimately given.
    private async Task NotifyAsync(ApprovalDto approval, CancellationToken cancellationToken)
    {
        foreach (IApprovalObserver observer in observers
            .Where(candidate => candidate.SubjectType == approval.SubjectType))
        {
            await observer.OnSettledAsync(approval, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<RaisableTypeDto>> DocumentTypesAsync(
        CancellationToken cancellationToken = default)
    {
        // A type appears here when a chain is configured for it. Without one there is
        // nobody to send the request to, and offering it would be a form that always
        // comes back "no approval chain is configured for this".
        List<ApprovalTemplate> defaults = await dbContext.ApprovalTemplates
            .AsNoTracking()
            .Where(template => template.IsActive && template.IsDefault)
            .ToListAsync(cancellationToken);

        // Module-driven types are listed too, marked Raisable = false, rather than left
        // out as they used to be. Leaving them out meant a loan page or a sickness form
        // had no way to learn that the company's chain asks the sender to sign before it
        // posted, so the first anybody heard of the requirement was the refusal — and a
        // refused submission is a form somebody fills in twice.
        //
        // POST /approvals still refuses them; see RaiseAsync, which enforces that rule
        // rather than relying on this list to hide them.
        return
        [
            .. defaults
                .GroupBy(template => template.DocumentType, StringComparer.OrdinalIgnoreCase)
                .Select(group => new RaisableTypeDto
                {
                    Key = group.Key,
                    Label = Humanise(group.Key),
                    Fields = ApprovalIntake.FieldsFor(group.Key),
                    Attachments = group.First().Attachments,
                    Signatures = group.First().Signatures,
                    Raisable = !ApprovalIntake.IsModuleDriven(group.Key),
                })
                .OrderBy(type => type.Label, StringComparer.OrdinalIgnoreCase),
        ];
    }

    private static string Humanise(string key) => ApprovalDocumentTypes.Humanise(key);

    public async Task<ApprovalResult> RaiseAsync(
        RaiseApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        string? documentType = Trimmed(request.DocumentType);

        if (documentType is null)
        {
            return ApprovalResult.Failed(
                ApprovalOutcome.TemplateNotFound, "Pick a request type.");
        }

        // The rule this endpoint exists to enforce. A module-driven type creates its
        // record first and then asks for a decision on it: leave reserves days against a
        // balance, a loan computes a repayment schedule. Raising one here would make an
        // approval with nothing behind it — approved leave that was never booked, which
        // the settlement observer skips in silence because there is no request to update.
        if (ApprovalIntake.IsModuleDriven(documentType))
        {
            return ApprovalResult.Failed(
                ApprovalOutcome.NotAllowed,
                $"A {Humanise(documentType).ToLowerInvariant()} is raised from its own "
                + "screen, which records the request as well as asking for a decision.");
        }

        string? title = Trimmed(request.Title);

        if (title is null)
        {
            return ApprovalResult.Failed(
                ApprovalOutcome.NotAllowed, "Say what the request is.");
        }

        if (title.Length > ApprovalIntake.LongestTitle)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotAllowed, "That title is too long.");
        }

        (string field, ApprovalIntake.FieldRefusal refusal) =
            ApprovalIntake.Check(documentType, request.Fields);

        if (refusal != ApprovalIntake.FieldRefusal.None)
        {
            return ApprovalResult.Failed(
                ApprovalOutcome.NotAllowed, Explain(documentType, field, refusal));
        }

        // Through StartAsync, so an intake request resolves its approvers, snapshots its
        // template and records its submission exactly as a module-driven one does. The
        // only differences are the subject and the field map.
        return await StartAsync(
            new StartApprovalRequest
            {
                DocumentType = documentType,

                // Self-referential, filled in by StartAsync once the id exists. The
                // engine insists every instance has a subject, and for an intake request
                // the approval is the record — so it is its own subject rather than a
                // row pointing at nothing.
                SubjectType = ApprovalIntake.SubjectType,
                SubjectId = Guid.Empty,
                SubjectEmployeeId = await currentEmployee.IdAsync(cancellationToken),
                Title = title,
                Summary = Trimmed(request.Summary),
                IntakeValues = Tidy(documentType, request.Fields),
                TemplateId = request.TemplateId,
                FileIds = request.FileIds,
                SignatureFileId = request.SignatureFileId,
            },
            cancellationToken);
    }

    // Trimmed, and reduced to the keys the schema actually names — so the stored map is
    // what the type asked for and nothing else, in the schema's own spelling.
    private static Dictionary<string, string?> Tidy(
        string documentType,
        IReadOnlyDictionary<string, string?> values)
    {
        Dictionary<string, string?> tidied = new(StringComparer.Ordinal);

        foreach (IntakeField field in ApprovalIntake.FieldsFor(documentType))
        {
            string? value = values.FirstOrDefault(pair =>
                string.Equals(pair.Key, field.Key, StringComparison.OrdinalIgnoreCase)).Value;

            if (!string.IsNullOrWhiteSpace(value))
            {
                tidied[field.Key] = value.Trim();
            }
        }

        return tidied;
    }

    private static string Explain(
        string documentType,
        string field,
        ApprovalIntake.FieldRefusal refusal)
    {
        string label = ApprovalIntake.FieldsFor(documentType)
            .FirstOrDefault(candidate =>
                string.Equals(candidate.Key, field, StringComparison.OrdinalIgnoreCase))
            ?.Label
            ?? field;

        return refusal switch
        {
            ApprovalIntake.FieldRefusal.Missing => $"{label} is needed.",
            ApprovalIntake.FieldRefusal.NotANumber => $"{label} has to be a number.",
            ApprovalIntake.FieldRefusal.NotADate =>
                $"{label} has to be a date, written as YYYY-MM-DD.",
            ApprovalIntake.FieldRefusal.NotAnOption => $"{label} is not one of the choices.",
            ApprovalIntake.FieldRefusal.TooLong => $"{label} is too long.",
            ApprovalIntake.FieldRefusal.Unknown =>
                $"This kind of request does not ask for '{field}'.",
            _ => "That request was not accepted.",
        };
    }

    public async Task<ApprovalResult> CommentAsync(
        Guid id,
        string message,
        CancellationToken cancellationToken = default)
    {
        string? note = Trimmed(message);

        if (note is null)
        {
            return ApprovalResult.Failed(
                ApprovalOutcome.NotAllowed, "A comment needs something in it.");
        }

        ApprovalInstance? instance = await dbContext.ApprovalInstances
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (instance is null)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotFound);
        }

        if (CurrentUser() is not Guid actor)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotTheApprover);
        }

        // Party to the chain: the person who raised it, or anybody a step resolved to.
        // Not the module permission — an approver need not hold it to have been asked
        // to decide, which is the same reasoning the decide path uses.
        //
        // Deliberately not restricted to the step currently waiting. An approver three
        // steps down who can already see the request has something useful to say about
        // it before it reaches them, and silence until their turn is how a chain spends
        // a week finding out the receipt was missing.
        bool party = instance.SubmittedByUserId == actor;

        if (!party)
        {
            List<ApprovalStepInstance> steps = await dbContext.ApprovalStepInstances
                .AsNoTracking()
                .Where(step => step.InstanceId == id)
                .ToListAsync(cancellationToken);

            foreach (ApprovalStepInstance step in steps)
            {
                // As above: being party to the conversation is not the same as being
                // allowed to decide it, and somebody should be able to comment on a
                // request about themselves.
                if (await CanActAsync(step, actor, null, cancellationToken))
                {
                    party = true;

                    break;
                }
            }
        }

        if (!party)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotTheApprover);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // No step order: a comment is about the request, not about one step of it.
        Record(instance, ApprovalEventTypes.Commented, stepOrder: null, note, now);

        // The instance itself is untouched — a comment is not a decision, and bumping
        // the status or the round would make the history say one happened.
        instance.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return ApprovalResult.Ok(await ProjectAsync(instance, cancellationToken));
    }

    public async Task<ApprovalResult> ResubmitAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ApprovalInstance? instance = await dbContext.ApprovalInstances
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (instance is null)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotFound);
        }

        if (ApprovalLifecycle.Next(instance.Status, ApprovalAction.Resubmit)
            is not ApprovalStatus next)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotAllowed);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Every step starts again, including ones already approved. Resuming from the
        // step that returned it would mean the approvals already given were given to a
        // different document — whoever signed the original never saw what went through.
        List<ApprovalStepInstance> steps = await dbContext.ApprovalStepInstances
            .Where(step => step.InstanceId == instance.Id)
            .ToListAsync(cancellationToken);

        foreach (ApprovalStepInstance step in steps)
        {
            step.Status = ApprovalStepStatus.Pending;
            step.DecidedByUserId = null;
            step.DecidedAt = null;
            step.Note = null;
            step.SkippedReason = null;

            // Re-resolved, not reused: the manager may have changed while it sat with
            // the submitter, and the new one is who should be asked. The role id comes
            // from the step's own snapshot, so a template edited in the meantime cannot
            // redirect this round to a different queue.
            ResolvedApprover resolved = await resolution.ResolveAsync(
                step.Approver,
                instance.SubjectEmployeeId,
                step.RoleId,
                step.Required,
                step.Fallback,
                cancellationToken);

            Apply(step, resolved);
        }

        instance.Status = next;
        instance.Round += 1;
        instance.DecidedAt = null;
        instance.UpdatedAt = now;

        Record(instance, ApprovalEventTypes.Resubmitted, null, null, now);

        await SettleAsync(instance, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);

        ApprovalDto resubmitted = (await GetAsync(id, Viewer.Everything, cancellationToken))!;

        // reask, because this is a second round: the approver who returned it is being
        // asked again, about a document they have already seen once, and the notice they
        // read the first time is not a way of asking.
        await notices.OnMovedAsync(resubmitted, reask: true, cancellationToken);

        return ApprovalResult.Ok(resubmitted);
    }

    public async Task<ApprovalResult> RedescribeAsync(
        Guid id,
        string? title,
        string? summary,
        CancellationToken cancellationToken = default)
    {
        ApprovalInstance? instance = await dbContext.ApprovalInstances
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (instance is null)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotFound);
        }

        // A settled chain's record of what it decided is not editable. Draft and
        // InProgress are the two states where nothing has been concluded. The caller
        // checks the individual steps as well — this is the coarser guard, so the rule
        // holds whatever else ever calls it.
        if (instance.Status is not (ApprovalStatus.Draft or ApprovalStatus.InProgress))
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotAllowed);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        instance.Title = Trimmed(title);
        instance.Summary = Trimmed(summary);
        instance.UpdatedAt = now;

        // On the timeline, so a reader can see the request changed under the chain rather
        // than wondering why the summary does not match what they remember.
        Record(instance, ApprovalEventTypes.Amended, null, "The request was amended.", now);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ApprovalResult.Ok((await GetAsync(id, Viewer.Everything, cancellationToken))!);
    }

    public async Task<ApprovalResult> WithdrawMineAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (CurrentUser() is not Guid userId)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotFound);
        }

        // Theirs to withdraw, or nothing. NotFound rather than a refusal for somebody
        // else's request, so a stranger's id tells the caller nothing about whether it
        // exists - the same answer MineAsync would give.
        bool theirs = await dbContext.ApprovalInstances
            .AsNoTracking()
            .AnyAsync(
                instance => instance.Id == id && instance.SubmittedByUserId == userId,
                cancellationToken);

        return theirs
            ? await CancelAsync(id, reason, cancellationToken)
            : ApprovalResult.Failed(ApprovalOutcome.NotFound);
    }

    public async Task<ApprovalResult> CancelAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ApprovalInstance? instance = await dbContext.ApprovalInstances
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (instance is null)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotFound);
        }

        if (ApprovalLifecycle.Next(instance.Status, ApprovalAction.Cancel)
            is not ApprovalStatus next)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotAllowed);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        instance.Status = next;
        instance.DecidedAt = now;
        instance.UpdatedAt = now;

        Record(instance, ApprovalEventTypes.Cancelled, null, Trimmed(reason), now);

        await dbContext.SaveChangesAsync(cancellationToken);

        ApprovalDto cancelled = (await GetAsync(id, Viewer.Everything, cancellationToken))!;

        // Nothing is waiting on anybody any more, so the notice comes back off whoever
        // was holding it. Withdrawing a request and leaving it in somebody's queue is how
        // an approver spends a morning on a decision nobody needed.
        await notices.OnMovedAsync(cancelled, cancellationToken: cancellationToken);

        return ApprovalResult.Ok(cancelled);
    }

    // Snapshots the template into the run and works out who each step lands on.
    // Nothing to act on, and something still needing it. Both halves matter:
    //
    // A later required step with nobody behind it does not refuse the chain — the steps
    // before it are real work somebody should get on with, and blocking there with the
    // reason written on it is how the org chart gets fixed. That is what
    // ARequiredStepWithNobodyToAskBlocksAndSaysWhy pins down.
    //
    // A chain whose FIRST pending step has nobody behind it is different: it can never
    // move at all. And the all-optional case where every step was skipped is different
    // again — nothing is pending, so it settles as approved rather than being refused.
    //
    // The first step specifically, because that is the only one the chain ever opens on.
    // Asking whether any pending step had somebody was the same question only for a
    // single-step chain, and wrong the moment a later step resolved: the run started,
    // sat on an unresolvable first step, and could then be neither approved nor
    // explained — while the module that submitted it had been told it succeeded. A
    // workforce request raised by anybody with no line manager recorded landed exactly
    // there, every owner included.
    //
    // Returns the offending step so the caller can pass on the reason it already wrote,
    // in words somebody can act on: "No line manager is recorded for this employee."
    private ApprovalStepInstance? Unstartable(ApprovalInstance instance)
    {
        ApprovalStepInstance? first = dbContext.ApprovalStepInstances.Local
            .Where(step => step.InstanceId == instance.Id
                && step.Status == ApprovalStepStatus.Pending)
            .OrderBy(step => step.Sequence)
            .FirstOrDefault();

        return first is not null
            && first.ResolvedUserId is null
            && first.ResolvedRoleId is null
                ? first
                : null;
    }

    // Nothing has been saved, but the context is scoped and may serve another call before
    // it is disposed. Leaving a half-built approval tracked would let an unrelated
    // SaveChanges commit the very rows this refused to create.
    private void Discard(ApprovalInstance instance)
    {
        foreach (ApprovalStepInstance step in dbContext.ApprovalStepInstances.Local
            .Where(step => step.InstanceId == instance.Id)
            .ToList())
        {
            dbContext.Entry(step).State = EntityState.Detached;
        }

        dbContext.Entry(instance).State = EntityState.Detached;
    }

    // What the rules say about what was sent. Null when there is nothing wrong.
    private static ApprovalOutcome? AttachmentProblem(
        AttachmentRules rules,
        IReadOnlyList<Guid> fileIds)
    {
        if (rules.Required && fileIds.Count == 0)
        {
            return ApprovalOutcome.AttachmentRequired;
        }

        return fileIds.Count > 0 && !rules.Permits
            ? ApprovalOutcome.AttachmentNotAllowed
            : null;
    }

    // The submitter's declaration, checked the same way and at the same moment.
    //
    // A signature sent to a chain that does not ask for one is kept rather than refused,
    // unlike a stray attachment. The difference is what each is: an attachment nobody
    // asked for is evidence appearing on a record that did not request it, while somebody
    // signing a request they did not have to sign has only said something true about
    // themselves. Refusing it would mean a form that collects a signature for its own
    // reasons cannot submit at all.
    private async Task<ApprovalOutcome?> SignatureProblemAsync(
        SignatureRules rules,
        Guid? signatureFileId,
        CancellationToken cancellationToken)
    {
        if (rules.SubmitterSigns && signatureFileId is null)
        {
            return ApprovalOutcome.SubmitterSignatureRequired;
        }

        return signatureFileId is Guid signature
            && !await IsSignatureAsync(signature, cancellationToken)
                ? ApprovalOutcome.SignatureNotAllowed
                : null;
    }

    // Links files already uploaded through the files module. False when any id is not an
    // approval attachment in this tenant — the tenant filter answers the second half on
    // its own, so another company's file is simply not found.
    private async Task<bool> AttachAsync(
        ApprovalInstance instance,
        IReadOnlyList<Guid> fileIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (fileIds.Count == 0)
        {
            return true;
        }

        List<Guid> wanted = [.. fileIds.Distinct()];

        List<Guid> usable = await dbContext.StoredFiles
            .Where(file => wanted.Contains(file.Id)
                && file.Purpose == FilePurpose.ApprovalAttachment)
            .Select(file => file.Id)
            .ToListAsync(cancellationToken);

        if (usable.Count != wanted.Count)
        {
            return false;
        }

        foreach (Guid fileId in usable)
        {
            dbContext.ApprovalAttachments.Add(new ApprovalAttachment
            {
                Id = Guid.NewGuid(),
                InstanceId = instance.Id,
                FileId = fileId,

                // Stamped with the round it arrived in, so a note that came only after
                // the request was returned reads as exactly that.
                Round = instance.Round,
                UploadedByUserId = CurrentUser(),
                UploadedAt = now,
            });
        }

        return true;
    }

    public async Task<ApprovalResult> ReresolveAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ApprovalInstance? instance = await dbContext.ApprovalInstances
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (instance is null)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotFound);
        }

        // Only a live run. Asking a finished approval to look again would be asking it to
        // reopen, which is what resubmitting is for.
        if (instance.Status != ApprovalStatus.InProgress)
        {
            return ApprovalResult.Failed(ApprovalOutcome.NotAllowed);
        }

        (int found, int lost) = await ReresolvePendingAsync(instance, cancellationToken);

        if (found > 0 || lost > 0)
        {
            // Recorded, because a step quietly acquiring an approver — or quietly losing
            // the one it had — is exactly the kind of change somebody will later need to
            // account for.
            Record(
                instance,
                ApprovalEventTypes.Reresolved,
                null,
                found > 0 && lost > 0
                    ? $"{found} step(s) found an approver, {lost} lost theirs."
                    : found > 0
                        ? $"{found} step(s) found an approver."
                        : $"{lost} step(s) lost their approver.",
                timeProvider.GetUtcNow());

            instance.UpdatedAt = timeProvider.GetUtcNow();

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        ApprovalDto reresolved = (await GetAsync(id, Viewer.Everything, cancellationToken))!;

        // Whoever the step landed on now. The point of re-resolving is that nobody could
        // act before and somebody can now, which makes this the only thing that could
        // ever tell them: the step had no approver, so no decision path ran against it.
        //
        // Unconditional rather than only when something moved, because a re-resolution
        // that changed nothing raises nothing — the person already being waited on keeps
        // the notice they have.
        await notices.OnMovedAsync(reresolved, cancellationToken: cancellationToken);

        return ApprovalResult.Ok(reresolved);
    }

    public async Task<int> ReresolveAroundAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        // The chains this person is holding up. Pending steps only — a step they have
        // already answered is a decision, and nothing about them leaving unmakes it.
        List<Guid> instanceIds = await dbContext.ApprovalStepInstances
            .AsNoTracking()
            .Where(step => step.ResolvedEmployeeId == employeeId
                && step.Status == ApprovalStepStatus.Pending)
            .Select(step => step.InstanceId)
            .Distinct()
            .ToListAsync(cancellationToken);

        if (instanceIds.Count == 0)
        {
            return 0;
        }

        List<ApprovalInstance> instances = await dbContext.ApprovalInstances
            .Where(instance => instanceIds.Contains(instance.Id)
                && instance.Status == ApprovalStatus.InProgress)
            .ToListAsync(cancellationToken);

        DateTimeOffset now = timeProvider.GetUtcNow();
        int moved = 0;
        List<Guid> told = [];

        foreach (ApprovalInstance instance in instances)
        {
            (int found, int lost) = await ReresolvePendingAsync(instance, cancellationToken);

            if (found == 0 && lost == 0)
            {
                continue;
            }

            told.Add(instance.Id);

            // Says why it happened, unlike the endpoint's wording. "Somebody asked this
            // chain to look again" and "the person it was waiting on has left" are
            // different facts, and the second is the one that explains the gap in the
            // timeline to whoever reads it later.
            Record(
                instance,
                ApprovalEventTypes.Reresolved,
                null,
                found > 0
                    ? $"The approver left; {found} step(s) found somebody else."
                    : $"The approver left; {lost} step(s) are now waiting on nobody.",
                now);

            instance.UpdatedAt = now;
            moved++;
        }

        if (moved > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        // After the save, like every other notice: the step has to actually be pointing at
        // its new approver before anybody is told it is theirs. Read back one by one
        // rather than in a batch because the bell needs the projected chain — the title,
        // the submitter, the step's own label — and there are seldom more than a handful.
        foreach (Guid instanceId in told)
        {
            if (await GetAsync(instanceId, Viewer.Everything, cancellationToken)
                is ApprovalDto chain)
            {
                await notices.OnMovedAsync(chain, cancellationToken: cancellationToken);
            }
        }

        return moved;
    }

    // Asks again for every pending step there is nobody to ask, and reports how many
    // found somebody. That means a step with nothing behind it, and a step named on
    // somebody who has since left or had their access here withdrawn — which reads as
    // waiting on a person and is waiting on nobody.
    //
    // A step waiting on a named person who can still act is left alone: re-resolving
    // those would move work away from somebody who is looking at it.
    private async Task<(int Found, int Lost)> ReresolvePendingAsync(
        ApprovalInstance instance,
        CancellationToken cancellationToken)
    {
        List<ApprovalStepInstance> pending = await dbContext.ApprovalStepInstances
            .Where(step => step.InstanceId == instance.Id
                && step.Status == ApprovalStepStatus.Pending)
            .ToListAsync(cancellationToken);

        List<ApprovalStepInstance> stuck = [];

        foreach (ApprovalStepInstance step in pending)
        {
            bool nobody = step.ResolvedUserId is null && step.ResolvedRoleId is null;

            // Asked per step rather than in the query: "can this account still act" is
            // the resolver's rule, and asking the database the same question a second
            // way here is how the two drift apart.
            if (nobody
                || (step.ResolvedUserId is Guid named
                    && !await resolution.CanStillActAsync(named, cancellationToken)))
            {
                stuck.Add(step);
            }
        }

        int found = 0;
        int lost = 0;

        foreach (ApprovalStepInstance step in stuck)
        {
            ResolvedApprover resolved = await resolution.ResolveAsync(
                step.Approver,
                instance.SubjectEmployeeId,
                step.RoleId,
                step.Required,

                // The snapshot, not the template's rule as it stands now. A step being
                // asked again months later is asked under the rule it was submitted
                // under, which is the whole reason the snapshot exists.
                step.Fallback,
                cancellationToken);

            if (!resolved.Found)
            {
                // Still nobody. The reason is refreshed rather than left as it was, so a
                // step that was stuck for one reason and is now stuck for another says
                // which — "no head recorded" becoming "the head has left" is worth seeing.
                step.SkippedReason = resolved.Reason;

                // A step that *had* somebody and now has nobody is a change, and has to
                // be counted as one. Counting only the steps that found an approver left
                // the name of somebody who had gone on the step, because the caller saw
                // nothing to save.
                if (step.ResolvedUserId is not null || step.ResolvedRoleId is not null)
                {
                    Apply(step, resolved);
                    lost++;
                }

                continue;
            }

            step.SkippedReason = null;
            Apply(step, resolved);
            found++;
        }

        return (found, lost);
    }

    private async Task BuildStepsAsync(
        ApprovalInstance instance,
        IReadOnlyList<ApprovalTemplateStep> steps,
        SignatureRules signatures,
        CancellationToken cancellationToken)
    {
        foreach (ApprovalTemplateStep template in steps)
        {
            ResolvedApprover resolved = await resolution.ResolveAsync(
                template.Approver,
                instance.SubjectEmployeeId,
                template.RoleId,
                template.Required,
                template.Fallback,
                cancellationToken);

            ApprovalStepInstance step = new()
            {
                Id = Guid.NewGuid(),
                InstanceId = instance.Id,
                TemplateStepId = template.Id,
                Sequence = template.Sequence,

                // Copied, not read through. This is the snapshot: the label and the rule
                // as they were when the person was asked.
                Label = template.Label,
                Approver = template.Approver,
                RoleId = template.RoleId,
                Required = template.Required,

                // The two spellings folded into one. A chain whose rules say every
                // reviewer signs arrives here as true on each step, so the decision path
                // reads a single flag rather than reconciling a template rule with a step
                // rule every time somebody approves.
                RequiresSignature = template.RequiresSignature || signatures.ReviewerSigns,
                Fallback = template.Fallback,
                Status = ApprovalStepStatus.Pending,
            };

            Apply(step, resolved);

            dbContext.ApprovalStepInstances.Add(step);
        }
    }

    // A step nobody could be found for is skipped when it is optional, and left pending
    // with the reason when it is required — so a required approval never quietly
    // approves itself, and an optional one never blocks.
    // A step lands either on one person or on a queue, never on both — so this asks the
    // question that fits whichever kind it is.
    private async Task<bool> CanActAsync(
        ApprovalStepInstance step,
        Guid actor,
        Guid? subjectEmployeeId,
        CancellationToken cancellationToken) =>
        step.ResolvedRoleId is Guid roleId
            ? await resolution.HoldsRoleAsync(actor, roleId, subjectEmployeeId, cancellationToken)
            : step.ResolvedUserId == actor;

    private static void Apply(ApprovalStepInstance step, ResolvedApprover resolved)
    {
        if (resolved.Found)
        {
            step.ResolvedEmployeeId = resolved.EmployeeId;
            step.ResolvedUserId = resolved.UserId;
            step.ResolvedRoleId = resolved.RoleId;

            // Carried onto the step so the decision keeps explaining itself after the
            // delegation that caused it has expired or been deleted.
            step.Delegation = resolved.Delegation;
            return;
        }

        step.ResolvedEmployeeId = null;
        step.ResolvedUserId = null;
        step.ResolvedRoleId = null;
        step.Delegation = null;
        step.SkippedReason = resolved.Reason;

        if (!step.Required)
        {
            step.Status = ApprovalStepStatus.Skipped;
        }
    }

    // After building or rebuilding steps: if everything resolvable is already settled,
    // the run is finished. Without this a chain of optional unresolved steps would sit
    // in progress with nothing pending and nobody to ask.
    private async Task SettleAsync(
        ApprovalInstance instance,
        CancellationToken cancellationToken)
    {
        bool anythingPending = dbContext.ApprovalStepInstances.Local
            .Any(step => step.InstanceId == instance.Id
                && step.Status == ApprovalStepStatus.Pending)
            || await dbContext.ApprovalStepInstances
                .AnyAsync(
                    step => step.InstanceId == instance.Id
                        && step.Status == ApprovalStepStatus.Pending,
                    cancellationToken);

        if (!anythingPending)
        {
            instance.Status = ApprovalStatus.Approved;
            instance.DecidedAt = timeProvider.GetUtcNow();
        }
    }

    private Task<ApprovalStepInstance?> CurrentStepAsync(
        Guid instanceId,
        CancellationToken cancellationToken) =>
        dbContext.ApprovalStepInstances
            .Where(step => step.InstanceId == instanceId
                && step.Status == ApprovalStepStatus.Pending)
            .OrderBy(step => step.Sequence)
            .FirstOrDefaultAsync(cancellationToken);

    private void Record(
        ApprovalInstance instance,
        string type,
        int? stepOrder,
        string? note,
        DateTimeOffset at) =>
        dbContext.ApprovalEvents.Add(new ApprovalEvent
        {
            Id = Guid.NewGuid(),
            InstanceId = instance.Id,
            Type = type,
            StepOrder = stepOrder,
            ActorUserId = CurrentUser(),
            ActorName = requestContext.UserEmail,
            Note = note,
            At = at,
        });

    private static string EventFor(ApprovalStepStatus decision) => decision switch
    {
        ApprovalStepStatus.Approved => ApprovalEventTypes.Approved,
        ApprovalStepStatus.Rejected => ApprovalEventTypes.Rejected,
        ApprovalStepStatus.Returned => ApprovalEventTypes.Returned,
        ApprovalStepStatus.Skipped => ApprovalEventTypes.Skipped,
        _ => ApprovalEventTypes.Approved,
    };

    private async Task<ApprovalDto> ProjectAsync(
        ApprovalInstance instance,
        CancellationToken cancellationToken)
    {
        List<ApprovalStepDto> steps = await dbContext.ApprovalStepInstances
            .AsNoTracking()
            .Where(step => step.InstanceId == instance.Id)
            .OrderBy(step => step.Sequence)
            .Select(step => new ApprovalStepDto
            {
                Id = step.Id,
                Sequence = step.Sequence,
                Label = step.Label,
                Approver = step.Approver,
                Required = step.Required,
                RequiresSignature = step.RequiresSignature,
                ResolvedEmployeeId = step.ResolvedEmployeeId,
                ResolvedUserId = step.ResolvedUserId,

                // A person's name, or the access level's. One or the other is set, and a
                // screen shows "with Ada Okafor" or "with HR Admin" from the same field
                // rather than branching on which kind of step it is.
                ResolvedName = step.ResolvedRoleId != null
                    ? dbContext.AccessLevels
                        .Where(level => level.Id == step.ResolvedRoleId)
                        .Select(level => level.Name)
                        .FirstOrDefault()
                    : step.ResolvedEmployeeId != null
                        ? dbContext.Employees
                            .Where(employee => employee.Id == step.ResolvedEmployeeId)
                            .Select(employee => employee.FirstName + " " + employee.LastName)
                            .FirstOrDefault()

                        // An account with no employee record: the owner, standing in for
                        // a position nobody fills. Without this the step waits on
                        // somebody the screen cannot name.
                        : dbContext.Users
                            .Where(user => user.Id == step.ResolvedUserId)
                            .Select(user => user.FirstName + " " + user.LastName)
                            .FirstOrDefault(),
                ResolvedRoleId = step.ResolvedRoleId,
                Status = step.Status,
                DecidedByUserId = step.DecidedByUserId,
                DecidedAt = step.DecidedAt,
                Note = step.Note,
                SignatureFileId = step.SignatureFileId,

                // Signed after the query, like the attachments. A link with a lifetime
                // cannot come out of a projection.
                SignatureUrl = null,
                SkippedReason = step.SkippedReason,
                Delegation = step.Delegation,
            })
            .ToListAsync(cancellationToken);

        // Signature links, for the steps that carry one and for the submitter's
        // declaration. One call for the whole chain rather than one per signature, and
        // skipped entirely when nobody signed — which is most chains.
        List<Guid> signatures =
            [.. steps.Where(step => step.SignatureFileId is not null)
                .Select(step => step.SignatureFileId!.Value)];

        if (instance.SubmitterSignatureFileId is Guid declaration)
        {
            signatures.Add(declaration);
        }

        string? submitterSignatureUrl = null;

        if (signatures.Count > 0)
        {
            IReadOnlyDictionary<Guid, string> signed =
                await attachmentLinks.UrlsForAsync(signatures, cancellationToken);

            steps =
            [
                .. steps.Select(step => step.SignatureFileId is Guid file
                    && signed.TryGetValue(file, out string? url)
                        ? step with { SignatureUrl = url }
                        : step),
            ];

            if (instance.SubmitterSignatureFileId is Guid signedBySubmitter)
            {
                submitterSignatureUrl = signed.GetValueOrDefault(signedBySubmitter);
            }
        }

        List<ApprovalEvent> entries = await dbContext.ApprovalEvents
            .AsNoTracking()
            .Where(entry => entry.InstanceId == instance.Id)
            .OrderBy(entry => entry.At)
            .ToListAsync(cancellationToken);

        // The actor's name, resolved from the user id the event stored rather than read
        // off the event's own ActorName column.
        //
        // That column was filled with the signed-in user's email address, so a timeline
        // read "ada@acme.com approved this". Deriving the name here rather than
        // correcting the write also fixes every exchange already recorded, which a new
        // write would not — and a name that changes should change on the timeline too.
        //
        // Filtered by tenant explicitly: ApplicationUser is not ITenantScoped, so no
        // query filter applies to it and an unfiltered read by id would reach another
        // company's users.
        List<Guid> actors =
        [
            .. entries
                .Select(entry => entry.ActorUserId)
                .OfType<Guid>()
                .Distinct(),
        ];

        Dictionary<Guid, string> names = actors.Count == 0
            ? []
            : await dbContext.Users
                .AsNoTracking()
                .Where(user => dbContext.TenantMemberships.Any(membership =>
                        membership.UserId == user.Id
                        && membership.TenantId == instance.TenantId)
                    && actors.Contains(user.Id))
                .ToDictionaryAsync(
                    user => user.Id,
                    user => user.FirstName + " " + user.LastName,
                    cancellationToken);

        // The same memberships that tie an account to this company tie it to an
        // employee record, which is what a profile link needs. Tenant-filtered for the
        // reason above, and for the further one that the same account has a different
        // employee id at each company it belongs to.
        Dictionary<Guid, Guid> employees = actors.Count == 0
            ? []
            : await dbContext.TenantMemberships
                .AsNoTracking()
                .Where(membership => membership.TenantId == instance.TenantId
                    && actors.Contains(membership.UserId)
                    && membership.EmployeeId != null)
                .ToDictionaryAsync(
                    membership => membership.UserId,
                    membership => membership.EmployeeId!.Value,
                    cancellationToken);

        List<ApprovalEventDto> history =
        [
            .. entries.Select(entry => new ApprovalEventDto
            {
                Id = entry.Id,
                Type = entry.Type,
                StepOrder = entry.StepOrder,

                // The stored value is the fallback, not the answer: a deleted user, or
                // an event recorded with no user behind it, still has to say something.
                ActorName = entry.ActorUserId is Guid actor
                    && names.TryGetValue(actor, out string? name)
                    && !string.IsNullOrWhiteSpace(name)
                        ? name
                        : entry.ActorName,
                ActorEmployeeId = entry.ActorUserId is Guid acting
                    && employees.TryGetValue(acting, out Guid employeeId)
                        ? employeeId
                        : null,
                Note = entry.Note,
                At = entry.At,
            }),
        ];

        List<ApprovalAttachmentDto> attachments = await dbContext.ApprovalAttachments
            .AsNoTracking()
            .Where(attachment => attachment.InstanceId == instance.Id)

            // Newest round first: what arrived most recently is what an approver looking
            // at this now has not yet seen.
            .OrderByDescending(attachment => attachment.Round)
            .ThenByDescending(attachment => attachment.UploadedAt)
            .Select(attachment => new ApprovalAttachmentDto
            {
                Id = attachment.Id,
                FileId = attachment.FileId,
                FileName = dbContext.StoredFiles
                    .Where(file => file.Id == attachment.FileId)
                    .Select(file => file.FileName)
                    .FirstOrDefault() ?? "Unknown",
                ContentType = dbContext.StoredFiles
                    .Where(file => file.Id == attachment.FileId)
                    .Select(file => file.ContentType)
                    .FirstOrDefault() ?? "application/octet-stream",
                SizeBytes = dbContext.StoredFiles
                    .Where(file => file.Id == attachment.FileId)
                    .Select(file => file.SizeBytes)
                    .FirstOrDefault(),
                UploadedByName = dbContext.Users
                    .Where(user => user.Id == attachment.UploadedByUserId)
                    .Select(user => user.FirstName + " " + user.LastName)
                    .FirstOrDefault(),
                Round = attachment.Round,
                UploadedAt = attachment.UploadedAt,

                // Signed after the query. A link with a lifetime cannot come out of a
                // projection.
                Url = null,
            })
            .ToListAsync(cancellationToken);

        if (attachments.Count > 0)
        {
            IReadOnlyDictionary<Guid, string> urls = await attachmentLinks.UrlsForAsync(
                attachments.Select(attachment => attachment.FileId), cancellationToken);

            attachments =
            [
                .. attachments.Select(attachment =>
                    urls.TryGetValue(attachment.FileId, out string? url)
                        ? attachment with { Url = url }
                        : attachment),
            ];
        }

        // The rules are read through from the template rather than snapshotted onto the
        // instance. They are validation, applied at the moment somebody submits — unlike
        // the steps, which are state and must not shift under a running chain.
        AttachmentRules rules = await dbContext.ApprovalTemplates
            .AsNoTracking()
            .Where(template => template.Id == instance.TemplateId)
            .Select(template => template.Attachments)
            .FirstOrDefaultAsync(cancellationToken) ?? AttachmentRules.None;

        // The step it is stopped against, if it is stopped: pending, and with neither a
        // person nor a queue behind it. The account matters as much as the employee
        // record, because deciding reads the account — a step the owner stands in on has
        // no employee behind it and is still answerable today.
        ApprovalStepDto? blocked = steps.FirstOrDefault(step =>
            step.Status == ApprovalStepStatus.Pending
            && step.ResolvedEmployeeId is null
            && step.ResolvedUserId is null
            && step.ResolvedRoleId is null);

        // Who raised it. Read from the account rather than stored on the instance, so a
        // name change follows the person instead of freezing at submission.
        Submitter? submitter = instance.SubmittedByUserId is Guid submittedBy
            ? await dbContext.Users
                .AsNoTracking()
                .Where(user => user.Id == submittedBy)
                .Select(user => new Submitter(
                    dbContext.TenantMemberships
                        .Where(membership => membership.UserId == user.Id
                            && membership.TenantId == instance.TenantId)
                        .Select(membership => membership.EmployeeId)
                        .FirstOrDefault(),
                    user.FirstName + " " + user.LastName))
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        ApprovalStepDto? current = instance.Status == ApprovalStatus.InProgress
            ? steps.FirstOrDefault(step => step.Status == ApprovalStepStatus.Pending)
            : null;

        // The decisions, only for the person the chain is actually waiting on.
        //
        // AvailableFrom answers "which moves are legal from this status", which is a
        // question about the run and not about whoever is reading it: HR and the account
        // owner were offered approve, reject and return on a step sitting with the line
        // manager, and pressing one earned a refusal from DecideAsync. The rest stay —
        // submitting, resubmitting and cancelling are the module's own work, open to
        // anybody holding the permission.
        IReadOnlyList<ApprovalAction> available = ApprovalLifecycle.AvailableFrom(instance.Status);

        if (!await DecidableAsync(instance, current, cancellationToken))
        {
            available = [.. available.Where(action =>
                action is not (ApprovalAction.Approve
                    or ApprovalAction.Reject
                    or ApprovalAction.Return))];
        }

        return new ApprovalDto
        {
            Id = instance.Id,
            DocumentType = instance.DocumentType,
            SubjectType = instance.SubjectType,
            SubjectId = instance.SubjectId,
            SubjectEmployeeId = instance.SubjectEmployeeId,
            Title = instance.Title,
            Summary = instance.Summary,
            Fields = instance.IntakeValues,

            // The schema the values were filled in against, sent so the detail page can
            // label and order them without holding its own copy.
            FieldSchema = ApprovalIntake.FieldsFor(instance.DocumentType),
            SubmittedByUserId = instance.SubmittedByUserId,
            SubmittedByEmployeeId = submitter?.EmployeeId,
            SubmittedByName = submitter?.Name,
            Status = instance.Status,
            Round = instance.Round,
            Steps = steps,
            CurrentStep = current,

            // Live, and the step it is waiting on has nobody behind it. Derived rather
            // than stored: the thing that fixes it — appointing a head, assigning a level
            // — happens elsewhere entirely and would never come back to clear a flag.
            IsBlocked = instance.Status == ApprovalStatus.InProgress && blocked is not null,
            BlockedReason = blocked?.SkippedReason,
            Attachments = attachments,
            AttachmentRules = rules,
            RequiresSubmitterSignature = instance.RequiresSubmitterSignature,
            SubmitterSignatureFileId = instance.SubmitterSignatureFileId,
            SubmitterSignatureUrl = submitterSignatureUrl,
            AvailableActions = available,
            History = history,
            SubmittedAt = instance.SubmittedAt,
            DecidedAt = instance.DecidedAt,
        };
    }

    // Whether the reader is the person this step is waiting on — the same question
    // DecideAsync asks before it accepts anything, asked of a projection instead of a
    // decision, so what a screen offers and what the service allows cannot disagree.
    private async Task<bool> DecidableAsync(
        ApprovalInstance instance,
        ApprovalStepDto? current,
        CancellationToken cancellationToken)
    {
        if (current is null || CurrentUser() is not Guid actor)
        {
            return false;
        }

        // Nobody decides a request about themselves, except an owner who is the last
        // resort — a one-person company has no second pair of eyes anywhere.
        bool ownRequest = instance.SubjectEmployeeId is Guid subject
            ? await currentEmployee.IdAsync(cancellationToken) == subject
            : instance.SubmittedByUserId == actor;

        if (ownRequest
            && !await resolution.IsLastResortAsync(
                actor, current.ResolvedRoleId, cancellationToken))
        {
            return false;
        }

        return current.ResolvedRoleId is Guid roleId
            ? await resolution.HoldsRoleAsync(
                actor, roleId, instance.SubjectEmployeeId, cancellationToken)
            : current.ResolvedUserId == actor;
    }

    // An image uploaded for this purpose and nothing else. The purpose is the check:
    // the files module already refuses anything but an image under it, so a signature
    // cannot arrive as a spreadsheet by being renamed here.
    private async Task<bool> IsSignatureAsync(
        Guid fileId,
        CancellationToken cancellationToken) =>
        await dbContext.StoredFiles.AnyAsync(
            file => file.Id == fileId && file.Purpose == FilePurpose.ApprovalSignature,
            cancellationToken);

    private sealed record Submitter(Guid? EmployeeId, string Name);

    private static PagedResult<ApprovalDto> Empty(PagedQuery query) => new()
    {
        Items = [],
        Page = query.Page,
        PageSize = query.PageSize,
        TotalItems = 0,
    };

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
