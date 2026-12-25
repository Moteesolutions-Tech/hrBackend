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
        CancellationToken cancellationToken = default)
    {
        // A role needs no subject to resolve against — "someone in Finance" means the
        // same thing whoever the request is about — so it is answered before the
        // positional rules reach for their anchor.
        if (resolver == ApproverResolver.Role)
        {
            return await RoleAsync(roleId, subjectEmployeeId, cancellationToken);
        }

        // The positional rules answer "relative to whom". With no subject there is no
        // anchor, and guessing one would put the approval in front of somebody arbitrary.
        if (subjectEmployeeId is not Guid employeeId)
        {
            // Named in terms somebody can act on. This is what an owner hits on their
            // first request: completing tenant setup creates no employee record for
            // them, so "their line manager" has nothing to point at — and the old
            // wording described the engine's problem rather than theirs.
            return ResolvedApprover.Nobody(
                "Whoever raised this has no employee record, so a step asking for "
                + "their line manager or department head has nobody to point at.");
        }

        return resolver switch
        {
            ApproverResolver.LineManager => await LineManagerAsync(employeeId, cancellationToken),
            ApproverResolver.DepartmentHead => await DepartmentHeadAsync(employeeId, cancellationToken),
            _ => ResolvedApprover.Nobody($"Unsupported approver rule '{resolver}'."),
        };
    }

    public async Task<bool> HoldsRoleAsync(
        Guid userId,
        Guid roleId,
        CancellationToken cancellationToken = default) =>
        await EligibleHolders(roleId).AnyAsync(holder => holder == userId, cancellationToken)
            || await StandsInForAsync(userId, roleId, cancellationToken);

    // Whether this person is the owner catching a level nobody holds.
    //
    // The owner holds no access level by design, so a chain routed to one the company has
    // not given out yet would otherwise be unactionable by every account that exists —
    // which on a new tenant is every seeded chain asking for Payroll & Finance or HR
    // Admin. The bypass that keeps a company from locking itself out of its own levels is
    // the right thing to answer with, and it is read live, so it lapses the moment the
    // company appoints somebody.
    //
    // Narrow on purpose: only when the level has nobody in it at all. A level whose sole
    // holder cannot approve this particular request still resolves to nobody, because
    // somebody does hold it and the gap is about this request rather than the company.
    private async Task<bool> StandsInForAsync(
        Guid userId,
        Guid roleId,
        CancellationToken cancellationToken) =>
        !await EligibleHolders(roleId).AnyAsync(cancellationToken)
            && await Owners().AnyAsync(owner => owner == userId, cancellationToken);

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
        List<Guid> holders = await EligibleHolders(role).ToListAsync(cancellationToken);

        if (holders.Count == 0)
        {
            // Unless the company has an owner, who catches a level nobody holds rather
            // than let the request be refused outright — see StandsInForAsync. It stays a
            // role step: the owner is who may act on it, not what it asks for, so the
            // screen goes on naming the level.
            return await Owners().AnyAsync(cancellationToken)
                ? ResolvedApprover.ToRole(role, level.Name)
                : ResolvedApprover.Nobody($"Nobody currently holds {level.Name}.");
        }

        // Somebody approving their own request is not an approval, whether they were
        // named by position or reached through a role. If excluding them empties the
        // queue they were the only holder, and there is genuinely no second pair of eyes.
        if (subjectEmployeeId is Guid subject)
        {
            Guid? theirUserId = await dbContext.TenantMemberships
                .AsNoTracking()
                .Where(membership => membership.EmployeeId == subject)
                .Select(membership => (Guid?)membership.UserId)
                .FirstOrDefaultAsync(cancellationToken);

            if (theirUserId is Guid self && holders.All(holder => holder == self))
            {
                return ResolvedApprover.Nobody(
                    $"They are the only person holding {level.Name}.");
            }
        }

        return ResolvedApprover.ToRole(role, level.Name);
    }

    // Everyone who can act on a role step right now. Shared with the workflow engine,
    // which asks the same question of the same tables — see AccessLevelHolders.
    private IQueryable<Guid> EligibleHolders(Guid roleId) =>
        Common.AccessLevelHolders.UserIds(dbContext, roleId);

    private async Task<ResolvedApprover> LineManagerAsync(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        Guid? managerId = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.ManagerId)
            .FirstOrDefaultAsync(cancellationToken);

        if (managerId is not Guid manager)
        {
            // The owner stands in, exactly as they do for an access level nobody holds.
            // A company's first joiner has no manager by definition, and before this
            // their pack review could not start — which did not block them, because a
            // record with no chain counted as approved, so the review silently did not
            // happen. Waiting on a named person is the whole point of asking for one.
            //
            // Asked at resolution time, so the next chain goes to a real manager the
            // moment one is recorded. A step already sitting with the owner stays with
            // them: re-resolution deliberately leaves resolved steps alone rather than
            // moving work away from somebody looking at it.
            //
            // The "own manager" case below still resolves to nobody: an owner standing
            // in for somebody is a second pair of eyes, and approving your own is not.
            return await OwnerStandInAsync(employeeId, cancellationToken);
        }

        // Approving your own request is not an approval. It happens whenever a manager's
        // own record goes through a chain that asks for their manager and the data has
        // them reporting to themselves — rare, and silent when it is not caught.
        if (manager == employeeId)
        {
            return ResolvedApprover.Nobody("This employee is recorded as their own manager.");
        }

        return await DescribeAsync(manager, cancellationToken);
    }

    // The owner, as the approver of last resort for a positional step with nobody in it.
    //
    // They hold no employee record by design, so this resolves to their account alone —
    // which is enough, because a step is decided by whoever it resolved to and that
    // check reads the user, not the employee.
    //
    // Refused when the owner is the subject's own account: it would be them approving
    // their own pack, and the review exists precisely to be somebody else.
    private async Task<ResolvedApprover> OwnerStandInAsync(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        Guid? ownerUserId = await Owners().FirstOrDefaultAsync(cancellationToken) is Guid found
            && found != Guid.Empty
                ? found
                : null;

        if (ownerUserId is not Guid owner)
        {
            return ResolvedApprover.Nobody("No line manager is recorded for this employee.");
        }

        Guid? theirUserId = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.EmployeeId == employeeId
                && membership.TenantId == currentTenant.TenantId)
            .Select(membership => (Guid?)membership.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        if (theirUserId == owner)
        {
            return ResolvedApprover.Nobody(
                "No line manager is recorded for this employee, and they own the account.");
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
            return ResolvedApprover.Nobody("No head is recorded for this department.");
        }

        // Same problem as above, one level up: the head of a department approving their
        // own onboarding is not a second pair of eyes.
        if (head == employeeId)
        {
            return ResolvedApprover.Nobody("This employee is the head of their own department.");
        }

        return await DescribeAsync(head, cancellationToken);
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

        return ResolvedApprover.To(
            employeeId, found.UserId, $"{found.FirstName} {found.LastName}");
    }
}
