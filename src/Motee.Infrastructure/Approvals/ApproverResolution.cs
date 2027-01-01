using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Approvals;

internal sealed class ApproverResolution(
    MoteeDbContext dbContext,
    Application.Tenancy.ICurrentTenant currentTenant,
    TimeProvider timeProvider) : IApproverResolution
{
    public async Task<ResolvedApprover> ResolveAsync(
        ApproverResolver resolver,
        Guid? subjectEmployeeId,
        Guid? roleId = null,
        bool required = true,
        StepFallback? fallback = null,
        CancellationToken cancellationToken = default)
    {
        // A role needs no subject to resolve against — "someone in Finance" means the
        // same thing whoever the request is about — so it is answered before the
        // positional rules reach for their anchor.
        if (resolver == ApproverResolver.Role)
        {
            return await RoleAsync(roleId, subjectEmployeeId, required, cancellationToken);
        }

        // The positional rules answer "relative to whom". With no subject there is no
        // anchor, and guessing one would put the approval in front of somebody arbitrary.
        if (subjectEmployeeId is not Guid employeeId)
        {
            // This is what an owner hits on their own request: completing tenant setup
            // creates no employee record for them — the database forbids one — so "their
            // line manager" has nothing to point at, and a required step was refused
            // outright. The owner could not raise a headcount request for their own
            // company.
            //
            // So a required step falls to the owner, which for this case means to
            // whoever raised it. That is not a second pair of eyes and is not pretending
            // to be: an account with no employee record has no position in the org chart
            // for a chain to walk up, and refusing is not more honest than deciding —
            // it just means nothing can be requested at all. The decision is recorded as
            // their own (see ApprovalEventTypes.DecidedOwn).
            return await StandInAsync(
                "Whoever raised this has no employee record, so a step asking for "
                + "their line manager or department head has nobody to point at.",
                required,
                cancellationToken);
        }

        ResolvedApprover resolved = resolver switch
        {
            ApproverResolver.LineManager =>
                await LineManagerAsync(employeeId, required, cancellationToken),
            ApproverResolver.DepartmentHead =>
                await DepartmentHeadAsync(employeeId, required, cancellationToken),
            _ => ResolvedApprover.Nobody($"Unsupported approver rule '{resolver}'."),
        };

        // Asked last, of whoever the positional rule landed on. A role step answered
        // above never reaches here, which is right: a queue is not away, and "any one of
        // the people who hold HR Admin" is already the answer to somebody being out.
        return await OrAwayAsync(resolved, employeeId, required, fallback, cancellationToken);
    }

    public async Task<bool> HoldsRoleAsync(
        Guid userId,
        Guid roleId,
        Guid? subjectEmployeeId = null,
        CancellationToken cancellationToken = default)
    {
        Guid? subjectUserId = await UserOfAsync(subjectEmployeeId, cancellationToken);

        return await EligibleHolders(roleId, subjectUserId)
                .AnyAsync(holder => holder == userId, cancellationToken)
            || await StandsInForAsync(userId, roleId, subjectUserId, cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> HoldersAsync(
        Guid roleId,
        Guid? subjectEmployeeId = null,
        CancellationToken cancellationToken = default)
    {
        List<Guid> holders = await EligibleHolders(
                roleId, await UserOfAsync(subjectEmployeeId, cancellationToken))
            .ToListAsync(cancellationToken);

        // The owner, where excluding the subject left nobody — the same substitution
        // RoleAsync makes, so a caller counting how many people can act gets the number
        // that will actually be able to.
        return holders.Count > 0
            ? holders
            : await Owners().ToListAsync(cancellationToken);
    }

    public async Task<bool> IsLastResortAsync(
        Guid userId,
        Guid? roleId,
        CancellationToken cancellationToken = default)
    {
        // Only ever the owner. Everybody else reaches a step because the chain pointed at
        // them, and a chain pointing somebody at their own request is the thing this
        // whole area exists to prevent.
        if (!await Owners().AnyAsync(owner => owner == userId, cancellationToken))
        {
            return false;
        }

        // A positional step — their line manager, their department head. The only way one
        // of those lands on the subject themselves is OwnerStandInAsync below, which runs
        // when the position is vacant. So being the owner is the whole answer here.
        if (roleId is not Guid role)
        {
            return true;
        }

        // A role step is a queue, so "nobody else" has to be checked rather than assumed.
        // An owner who was also given HR Admin alongside two other people is not the last
        // resort for an HR step — they are one of three, and the other two are exactly
        // the second pair of eyes this is meant to find.
        return !await EligibleHolders(role).AnyAsync(holder => holder != userId, cancellationToken);
    }

    // Whether this person is the owner catching a level nobody else can answer for.
    //
    // The owner holds no access level by design, so a chain routed to one the company has
    // not given out yet would otherwise be unactionable by every account that exists —
    // which on a new tenant is every seeded chain asking for Payroll & Finance or HR
    // Admin. The bypass that keeps a company from locking itself out of its own levels is
    // the right thing to answer with, and it is read live, so it lapses the moment the
    // company appoints somebody.
    //
    // The subject is excluded from the count, which it did not used to be. A level whose
    // only holder is the person the request is about is, for this request, a level with
    // nobody in it: they cannot be their own second pair of eyes, so the step had nobody
    // and stalled. One HR person who also runs payroll could not get their own expense
    // claim approved at all.
    private async Task<bool> StandsInForAsync(
        Guid userId,
        Guid roleId,
        Guid? subjectUserId,
        CancellationToken cancellationToken) =>
        !await EligibleHolders(roleId, subjectUserId).AnyAsync(cancellationToken)
            && await Owners().AnyAsync(owner => owner == userId, cancellationToken);

    public Task<bool> CanStillActAsync(
        Guid userId,
        CancellationToken cancellationToken = default) =>
        dbContext.TenantMemberships
            .AsNoTracking()
            .AnyAsync(
                membership => membership.TenantId == currentTenant.TenantId
                    && membership.UserId == userId
                    && membership.Status == Domain.Tenants.MembershipStatus.Active,
                cancellationToken);

    // The owner of *this* company.
    //
    // Read from the membership, and filtered by the current company explicitly, because
    // memberships sit outside the tenant query filter. The account-level flag this used
    // to read was every owner on the platform: a step here with no holder would have
    // fallen to somebody who owns an unrelated company and merely happens to work here.
    private IQueryable<Guid> Owners() =>
        dbContext.TenantMemberships
            .Where(membership => membership.TenantId == currentTenant.TenantId
                && membership.IsOwner
                && membership.Status == Domain.Tenants.MembershipStatus.Active)
            .Select(membership => membership.UserId);

    private async Task<ResolvedApprover> RoleAsync(
        Guid? roleId,
        Guid? subjectEmployeeId,
        bool required,
        CancellationToken cancellationToken)
    {
        if (roleId is not Guid role)
        {
            return ResolvedApprover.Nobody("This step names no access level to ask.");
        }

        // A deactivated level grants nothing to anyone still holding it, so a step
        // pointing at one has nobody behind it however many people are assigned.
        AccessLevel? level = await dbContext.AccessLevels
            .AsNoTracking()
            .FirstOrDefaultAsync(
                candidate => candidate.Id == role && candidate.Status == AccessLevelStatus.Active,
                cancellationToken);

        if (level is null)
        {
            return ResolvedApprover.Nobody("The access level for this step no longer exists.");
        }

        // Checked now as well as at decision time. A step handed to an empty queue is
        // one nobody will ever see, and saying so at submission is the difference
        // between a chain that stalls visibly and one that stalls silently.
        //
        // The subject is excluded from the start rather than counted and then subtracted.
        // Somebody approving their own request is not an approval, whether they were
        // named by position or reached through a role, so for this request they are not
        // a holder at all — and the two cases that used to be distinguished here, "nobody
        // holds it" and "only they hold it", have the same answer.
        Guid? subjectUserId = await UserOfAsync(subjectEmployeeId, cancellationToken);

        if (!await EligibleHolders(role, subjectUserId).AnyAsync(cancellationToken))
        {
            // Which kind of empty it is. "Nobody holds this" and "the only person who
            // holds this is the one asking" both leave the step with nobody to ask, and
            // they are fixed differently — one by appointing somebody, the other by
            // appointing somebody *else*.
            string reason = subjectUserId is not null
                && await EligibleHolders(role).AnyAsync(cancellationToken)
                    ? $"{level.Name} is held only by the person this request is about."
                    : $"Nobody currently holds {level.Name}.";

            // Skipped rather than handed anywhere, when the chain said it could be. That
            // is what marking a step optional was for, and handing it to the owner
            // instead is why a new company's owner was approving every holiday: the
            // seeded HR step is optional precisely so a company with no HR team does not
            // need one.
            if (!required)
            {
                return ResolvedApprover.Nobody(reason);
            }

            // A required step cannot be skipped, so the owner catches it rather than let
            // the request be refused outright — see StandsInForAsync. It stays a role
            // step: the owner is who may act on it, not what it asks for, so the screen
            // goes on naming the level.
            return await Owners().AnyAsync(cancellationToken)
                ? ResolvedApprover.ToRole(role, level.Name)
                : ResolvedApprover.Nobody(reason);
        }

        return ResolvedApprover.ToRole(role, level.Name);
    }

    // Everyone who can act on a role step right now, leaving out whoever the request is
    // about. Shared with the workflow engine, which asks the same question of the same
    // tables — see AccessLevelHolders.
    private IQueryable<Guid> EligibleHolders(Guid roleId, Guid? exceptUserId = null)
    {
        IQueryable<Guid> holders = Common.AccessLevelHolders.UserIds(dbContext, roleId);

        return exceptUserId is Guid self
            ? holders.Where(holder => holder != self)
            : holders;
    }

    // The account behind an employee record, or null for neither.
    //
    // Not filtered by tenant: an employee id is unique across the platform, so the
    // membership it finds is the right one. The owner has no employee record at all,
    // which is why this is nullable rather than a lookup that always succeeds.
    private async Task<Guid?> UserOfAsync(
        Guid? employeeId,
        CancellationToken cancellationToken) =>
        employeeId is Guid id
            ? await dbContext.TenantMemberships
                .AsNoTracking()
                .Where(membership => membership.EmployeeId == id)
                .Select(membership => (Guid?)membership.UserId)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

    private async Task<ResolvedApprover> LineManagerAsync(
        Guid employeeId,
        bool required,
        CancellationToken cancellationToken)
    {
        Guid? managerId = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.ManagerId)
            .FirstOrDefaultAsync(cancellationToken);

        if (managerId is not Guid manager)
        {
            // The owner stands in, exactly as they do for an access level nobody holds,
            // and only for a step the chain requires. A company's first joiner has no
            // manager by definition, and before this their pack review could not start —
            // which did not block them, because a record with no chain counted as
            // approved, so the review silently did not happen. Waiting on a named person
            // is the whole point of asking for one.
            //
            // Asked at resolution time, so the next chain goes to a real manager the
            // moment one is recorded. A step already sitting with the owner stays with
            // them: re-resolution deliberately leaves resolved steps alone rather than
            // moving work away from somebody looking at it.
            return await StandInAsync(
                "No line manager is recorded for this employee.",
                required,
                cancellationToken);
        }

        // Approving your own request is not an approval. It happens whenever a manager's
        // own record goes through a chain that asks for their manager and the data has
        // them reporting to themselves — rare, and silent when it is not caught. Treated
        // as a vacancy for the same reason the department-head case below is: there is
        // nobody in the position as far as this request is concerned.
        if (manager == employeeId)
        {
            return await StandInAsync(
                "This employee is recorded as their own manager.",
                required,
                cancellationToken);
        }

        return await OrVacancyAsync(manager, required, cancellationToken);
    }

    // The owner, as the approver of last resort for a positional step with nobody in it.
    //
    // They hold no employee record by design, so this resolves to their account alone —
    // which is enough, because a step is decided by whoever it resolved to and that
    // check reads the user, not the employee.
    //
    // It no longer refuses when the owner is the subject's own account. That refusal was
    // right in principle — nobody is their own second pair of eyes — and wrong in effect:
    // the owner of a company with no line managers could not get their own headcount
    // request past step one, so the request was refused at submission and there was no
    // route at all. Where there is genuinely nobody else, somebody has to be able to
    // decide, and the history records that it was their own (see IsLastResortAsync and
    // the decided_own event).
    //
    // reason is why the position is empty, and every path that declines carries it back
    // out: an optional step, which is skipped rather than handed anywhere, and a company
    // with no owner to hand it to. It is a parameter because this is reached from four
    // different vacancies and the step has to say which one it hit — a department-head
    // step reading "no line manager is recorded" sends somebody to fix the wrong thing.
    private async Task<ResolvedApprover> StandInAsync(
        string reason,
        bool required,
        CancellationToken cancellationToken)
    {
        // Optional means skippable, and skipping is what the chain asked for. Handing it
        // to the owner instead is why a new company's owner approved every holiday.
        if (!required)
        {
            return ResolvedApprover.Nobody(reason);
        }

        Guid? ownerUserId = await Owners().FirstOrDefaultAsync(cancellationToken) is Guid found
            && found != Guid.Empty
                ? found
                : null;

        if (ownerUserId is not Guid owner)
        {
            return ResolvedApprover.Nobody(reason);
        }

        string name = await dbContext.Users
            .AsNoTracking()
            .Where(user => user.Id == owner)
            .Select(user => ((user.FirstName ?? string.Empty) + " " + (user.LastName ?? string.Empty))
                .Trim())
            .FirstOrDefaultAsync(cancellationToken) ?? "Account owner";

        return ResolvedApprover.ToUser(owner, string.IsNullOrWhiteSpace(name) ? "Account owner" : name);
    }

    private async Task<ResolvedApprover> DepartmentHeadAsync(
        Guid employeeId,
        bool required,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.DepartmentId)
            .FirstOrDefaultAsync(cancellationToken);

        if (departmentId is not Guid department)
        {
            return ResolvedApprover.Nobody("This employee is not in a department.");
        }

        Guid? headId = await dbContext.Departments
            .AsNoTracking()
            .Where(candidate => candidate.Id == department)
            .Select(candidate => candidate.HeadEmployeeId)
            .FirstOrDefaultAsync(cancellationToken);

        if (headId is not Guid head)
        {
            return await StandInAsync(
                "No head is recorded for this department.",
                required,
                cancellationToken);
        }

        // Same problem as above, one level up: the head of a department approving their
        // own onboarding is not a second pair of eyes. Treated as a vacancy rather than
        // as a refusal, because from this request's point of view that is what it is —
        // so a required step falls to the owner instead of stranding the chain.
        if (head == employeeId)
        {
            return await StandInAsync(
                "This employee is the head of their own department.",
                required,
                cancellationToken);
        }

        return await OrVacancyAsync(head, required, cancellationToken);
    }

    // A position whose incumbent cannot act is as empty as one nobody is in.
    //
    // A manager who has left, lost their account or had their access here withdrawn is
    // still in the org chart, so the position looks filled and the step looks like it is
    // waiting on a person. It is waiting on nobody. Treated as a vacancy for that reason:
    // a required step falls to the owner, an optional one is skipped, and either way the
    // reason carried back says which of the three it was.
    private async Task<ResolvedApprover> OrVacancyAsync(
        Guid employeeId,
        bool required,
        CancellationToken cancellationToken)
    {
        ResolvedApprover resolved = await DescribeAsync(employeeId, cancellationToken);

        return resolved.Found
            ? resolved
            : await StandInAsync(resolved.Reason!, required, cancellationToken);
    }

    // The step's configured answer to "the approver is away", applied to whoever the
    // positional rule landed on.
    //
    // Unavailable here means approved leave covering today — not "has left" and not "has
    // no account", which are vacancies that OrVacancyAsync already answers. This is about
    // somebody who holds the job and is not at their desk, which until now left the
    // request sitting in their queue until they came back.
    private async Task<ResolvedApprover> OrAwayAsync(
        ResolvedApprover resolved,
        Guid subjectEmployeeId,
        bool required,
        StepFallback? fallback,
        CancellationToken cancellationToken)
    {
        // Wait is the default and is what every chain did before this existed. A step
        // that found nobody, or landed on an account with no employee record — the owner
        // standing in — has nothing to redirect.
        if (fallback is null
            || fallback.Action == UnavailableAction.Wait
            || !resolved.Found
            || resolved.EmployeeId is not Guid approver)
        {
            return resolved;
        }

        // A live delegation already moved this, which is the company's own arrangement
        // for the person being away and beats anything configured on the step. It is also
        // why the Delegate rung of an escalation order is always a no-op: by the time a
        // fallback runs, any delegate has already been tried.
        if (resolved.Delegation is not null)
        {
            return resolved;
        }

        if (await AwayAsync(approver, cancellationToken) is not (DateOnly from, DateOnly to))
        {
            return resolved;
        }

        string away = $"{resolved.Name} is on leave.";

        if (fallback.Action == UnavailableAction.Skip)
        {
            // Honoured even on a required step. Skipping by instruction is a different
            // thing from skipping because nobody could be found, and the company said
            // which it wanted — so this does not go through StandInAsync.
            return ResolvedApprover.Nobody(away);
        }

        ResolvedApprover moved = fallback.Action switch
        {
            UnavailableAction.ReassignToManager =>
                await LineManagerAsync(approver, required: false, cancellationToken),
            UnavailableAction.ReassignToRole =>
                await RoleAsync(fallback.RoleId, subjectEmployeeId, required: false, cancellationToken),
            UnavailableAction.EscalateHierarchy =>
                await EscalateAsync(
                    fallback.Escalation, approver, subjectEmployeeId, cancellationToken),
            _ => ResolvedApprover.Nobody(away),
        };

        // Nobody to move it to, so it stays where it was. A queue somebody will read when
        // they are back beats no queue at all — and the alternative, handing it to the
        // owner, is what StandInAsync already does for a step with a genuine vacancy.
        if (!moved.Found || moved.EmployeeId == approver)
        {
            return resolved;
        }

        // Recorded as a redirect, which is what it is. Reusing StepDelegation rather than
        // adding a second shape means a screen that can already say "approved by Cara on
        // behalf of Ada" says the same thing here without changing — and the period is
        // the leave that caused it, which is the useful thing to show.
        //
        // This overwrites any delegation the person it moved *to* had applied. The step
        // records the hop that explains the most, and that is the one away from the
        // approver the chain originally named.
        return moved with
        {
            Delegation = new StepDelegation
            {
                FromEmployeeId = approver,
                FromName = resolved.Name!,
                Reason = away,
                PeriodStart = from,
                PeriodEnd = to,
            },
        };
    }

    // Each rung in turn until one answers.
    //
    // required is deliberately not threaded through: a rung that finds nobody has to fall
    // to the next rung, and StandInAsync would hand it to the owner instead and stop the
    // walk at the first empty position.
    private async Task<ResolvedApprover> EscalateAsync(
        IReadOnlyList<EscalationRung> rungs,
        Guid approverEmployeeId,
        Guid subjectEmployeeId,
        CancellationToken cancellationToken)
    {
        foreach (EscalationRung rung in rungs)
        {
            ResolvedApprover tried = rung switch
            {
                // Already applied before this method could run — see OrAwayAsync. Kept in
                // the enum so an order saved from the builder round-trips unchanged.
                EscalationRung.Delegate => ResolvedApprover.Nobody("Already tried."),

                EscalationRung.ManagersManager =>
                    await LineManagerAsync(approverEmployeeId, required: false, cancellationToken),

                EscalationRung.Hr =>
                    await RoleAsync(
                        await HrLevelAsync(cancellationToken),
                        subjectEmployeeId,
                        required: false,
                        cancellationToken),

                _ => ResolvedApprover.Nobody($"Unsupported escalation rung '{rung}'."),
            };

            if (tried.Found)
            {
                return tried;
            }
        }

        return ResolvedApprover.Nobody("No rung of the escalation order found anybody.");
    }

    // The level seeded as HR Admin, matched on its template slug rather than its name:
    // a company that renamed theirs to "People Ops" still has the level this means.
    private Task<Guid?> HrLevelAsync(CancellationToken cancellationToken)
    {
        string slug = Domain.Identity.Roles.ToSlug(Domain.Identity.Role.HrAdmin);

        return dbContext.AccessLevels
            .AsNoTracking()
            .Where(level => level.TemplateSlug == slug
                && level.Status == AccessLevelStatus.Active)
            .Select(level => (Guid?)level.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    // Approved leave covering today, or null when they are at work.
    //
    // Today from the clock rather than the tenant's calendar, matching DelegatedAsync
    // below — the two answer the same question about the same person and must not
    // disagree across a midnight.
    private async Task<(DateOnly From, DateOnly To)?> AwayAsync(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        DateOnly today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

        var span = await dbContext.LeaveRequests
            .AsNoTracking()
            .Where(request => request.EmployeeId == employeeId
                && request.Status == Domain.Leave.LeaveRequestStatus.Approved
                && request.StartDate <= today
                && request.EndDate >= today)
            .OrderBy(request => request.StartDate)
            .Select(request => new { request.StartDate, request.EndDate })
            .FirstOrDefaultAsync(cancellationToken);

        return span is null ? null : (span.StartDate, span.EndDate);
    }

    // Resolves a person, then applies any delegation they have set.
    //
    // The two are separate methods on purpose: the delegation lookup has to resolve the
    // delegate, and if it called this it would apply the delegate's own delegation and
    // keep going. DescribeDirectAsync is the version that stops.
    private async Task<ResolvedApprover> DescribeAsync(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        ResolvedApprover resolved = await DescribeDirectAsync(employeeId, cancellationToken);

        if (!resolved.Found)
        {
            return resolved;
        }

        // Applied only once the original approver is known to be actionable. A delegation
        // set by somebody who has since left should not redirect anything.
        return await DelegatedAsync(employeeId, resolved.Name!, cancellationToken) ?? resolved;
    }

    // Whoever this person has delegated their approvals to today, or null to leave the
    // step where it was.
    //
    // Deliberately not recursive. If A delegates to B and B delegates to C, this stops at
    // B: a chain of delegations is how work ends up with somebody three steps removed who
    // has no idea why they have it, and a cycle would not terminate at all.
    private async Task<ResolvedApprover?> DelegatedAsync(
        Guid approverEmployeeId,
        string approverName,
        CancellationToken cancellationToken)
    {
        DateOnly today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

        ApprovalDelegation? delegation = await dbContext.ApprovalDelegations
            .AsNoTracking()
            .Where(candidate => candidate.DelegatorEmployeeId == approverEmployeeId
                && candidate.StartDate <= today
                && candidate.EndDate >= today)
            .OrderBy(candidate => candidate.StartDate)
            .FirstOrDefaultAsync(cancellationToken);

        if (delegation is null)
        {
            return null;
        }

        ResolvedApprover delegate_ = await DescribeDirectAsync(
            delegation.DelegateEmployeeId, cancellationToken);

        // The delegate has left, or never had an account. Falling through to the original
        // approver is better than stranding the step on somebody who cannot act — the
        // delegator may be away, but their queue at least exists.
        if (!delegate_.Found)
        {
            return null;
        }

        return delegate_ with
        {
            Delegation = new StepDelegation
            {
                FromEmployeeId = approverEmployeeId,
                FromName = approverName,
                Reason = delegation.Reason,
                PeriodStart = delegation.StartDate,
                PeriodEnd = delegation.EndDate,
            },
        };
    }

    private async Task<ResolvedApprover> DescribeDirectAsync(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        var found = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => new
            {
                employee.FirstName,
                employee.LastName,
                employee.Status,

                // The account that can actually act. Somebody in the org chart without
                // a login cannot approve anything.
                UserId = dbContext.TenantMemberships
                    .Where(membership => membership.EmployeeId == employee.Id)
                    .Select(membership => (Guid?)membership.UserId)
                    .FirstOrDefault(),

                // And whether that account still has access here. Read separately from
                // the id because "no account" and "an account that is barred" are
                // different answers and a stuck step has to say which.
                AccountStatus = dbContext.TenantMemberships
                    .Where(membership => membership.EmployeeId == employee.Id)
                    .Select(membership => (Domain.Tenants.MembershipStatus?)membership.Status)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (found is null)
        {
            return ResolvedApprover.Nobody("The recorded approver no longer exists.");
        }

        // A leaver cannot approve. Their record survives for the history, and pointing a
        // live approval at them would leave it waiting on somebody who has gone —
        // which is precisely the queue nobody notices until it is weeks old.
        if (found.Status is Domain.Employees.EmployeeStatus.Inactive
            or Domain.Employees.EmployeeStatus.Deleted)
        {
            return ResolvedApprover.Nobody(
                $"{found.FirstName} {found.LastName} has left and cannot approve.");
        }

        if (found.UserId is null)
        {
            return ResolvedApprover.Nobody(
                $"{found.FirstName} {found.LastName} has no account and cannot approve.");
        }

        // Still employed, and barred from this company — suspended, locked, or restricted
        // to their own self-service. The employee row says Active in every one of those
        // cases, so without this the step waits on somebody who either cannot sign in or
        // holds nothing when they do.
        if (found.AccountStatus != Domain.Tenants.MembershipStatus.Active)
        {
            return ResolvedApprover.Nobody(
                $"{found.FirstName} {found.LastName} no longer has access here and "
                + "cannot approve.");
        }

        return ResolvedApprover.To(
            employeeId, found.UserId, $"{found.FirstName} {found.LastName}");
    }
}
