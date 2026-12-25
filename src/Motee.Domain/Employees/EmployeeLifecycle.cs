namespace Motee.Domain.Employees;

// Which status changes are legitimate. Without this any status reaches any other,
// so a leaver can be flipped back to Active from a dropdown with nothing recording
// that it happened.
public static class EmployeeLifecycle
{
    // Who is actually in post. Every figure that counts people has to agree on
    // this, or headcount and benefits report different workforces off the same
    // table: pending and onboarded have not started, so counting them inflates
    // everything from the day an offer lands; inactive has left, and deleted
    // was never meant to be there.
    public static readonly EmployeeStatus[] InPost =
    [
        EmployeeStatus.Active,
        EmployeeStatus.Probation,
        EmployeeStatus.OnLeave,
        EmployeeStatus.Offboarding,
    ];

    private static readonly Dictionary<EmployeeStatus, EmployeeStatus[]> Allowed = new()
    {
        // Pending is the earliest state, so nothing from here is backwards. Importing
        // 200 existing staff means recording people who are already Active — they
        // should not have to be walked through onboarding they finished years ago.
        [EmployeeStatus.Pending] =
            [EmployeeStatus.Onboarded, EmployeeStatus.Probation, EmployeeStatus.Active,
             EmployeeStatus.Offboarding, EmployeeStatus.Inactive],
        [EmployeeStatus.Onboarded] = [EmployeeStatus.Probation, EmployeeStatus.Active, EmployeeStatus.Offboarding],
        [EmployeeStatus.Probation] = [EmployeeStatus.Active, EmployeeStatus.Offboarding],
        [EmployeeStatus.Active] = [EmployeeStatus.OnLeave, EmployeeStatus.Offboarding],
        [EmployeeStatus.OnLeave] = [EmployeeStatus.Active, EmployeeStatus.Offboarding],
        // Active as well as Inactive: notice gets withdrawn. Someone resigns, is talked
        // out of it, and stays — which is not the same as rehiring a leaver, and the
        // rule below about leavers is about Inactive, not this.
        //
        // Without Active here, reactivating an offboarding left the record saying the
        // exit was cancelled while the employee row still said they were leaving.
        [EmployeeStatus.Offboarding] = [EmployeeStatus.Active, EmployeeStatus.Inactive],

        // A leaver stays a leaver. Rehiring is a new record or an explicit
        // reinstatement, not a status change.
        [EmployeeStatus.Inactive] = [],

        // The Deleted tab is a recycle bin, so restoring is expected.
        [EmployeeStatus.Deleted] =
            [EmployeeStatus.Pending, EmployeeStatus.Onboarded, EmployeeStatus.Probation,
             EmployeeStatus.Active, EmployeeStatus.OnLeave, EmployeeStatus.Offboarding,
             EmployeeStatus.Inactive],
    };

    public static bool CanMove(EmployeeStatus from, EmployeeStatus to)
    {
        // Saving a form without touching the status must not be rejected.
        if (from == to)
        {
            return true;
        }

        // Anything can be removed from the list; nothing is lost by it.
        if (to == EmployeeStatus.Deleted)
        {
            return true;
        }

        return Allowed.TryGetValue(from, out EmployeeStatus[]? next) && next.Contains(to);
    }

    // What the calendar says their status should be, or null if it has nothing to say.
    //
    // Nothing in the system moved a new hire to Active. Invitation created them Pending
    // and accepting made them Onboarded, and there it stopped — so somebody who had been
    // at their desk for a fortnight read as not employed, and every figure that counts
    // people left them out. The date was on the record the whole time.
    //
    // Only the two before-they-start statuses are touched, and only forwards. Everything
    // else is somebody's decision: coming off probation is a review, going on leave is a
    // request, leaving is a process. A clock that moved those would be overruling people.
    //
    // Probation rather than Active where the company runs one for this kind of
    // employment. Not an end date — see the probation-as-a-date proposal; this only
    // decides which door they come in through, and either model works with it.
    public static EmployeeStatus? Started(
        EmployeeStatus status,
        DateOnly? startDate,
        DateOnly today,
        int probationMonths)
    {
        if (status is not (EmployeeStatus.Pending or EmployeeStatus.Onboarded))
        {
            return null;
        }

        // Today or earlier. A hire added a fortnight after they started is employed the
        // moment they are recorded rather than when the job next runs.
        if (startDate is not DateOnly start || start > today)
        {
            return null;
        }

        EmployeeStatus became = probationMonths > 0
            ? EmployeeStatus.Probation
            : EmployeeStatus.Active;

        return CanMove(status, became) ? became : null;
    }

    public static IReadOnlyList<EmployeeStatus> NextFrom(EmployeeStatus from) =>
        from == EmployeeStatus.Deleted
            ? Allowed[from]
            : [.. Allowed.GetValueOrDefault(from, []), EmployeeStatus.Deleted];
}
