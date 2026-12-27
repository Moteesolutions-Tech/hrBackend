using Motee.Domain.Approvals;
using Motee.Domain.Common;

namespace Motee.Domain.Compensation;

// The period a quoted figure covers.
//
// Deliberately not PayFrequency, which already exists on EmploymentTypeConfig and
// answers a different question: how often payroll runs. A company can pay monthly
// while quoting an annual salary, and conflating the two would make "450,000" mean
// either a month's pay or a year's depending on a setting somewhere else.
public enum SalaryPeriod
{
    Yearly,
    Monthly,
}

public enum SalaryChangeType
{
    // The figure they were hired on. Written once, at intake, and never approved:
    // there is nobody to ask, because the offer was the decision.
    Starting,

    Increment,
    Promotion,

    // A correction, a currency change, a market adjustment — anything that is not a
    // raise in the ordinary sense.
    Adjustment,
}

public enum SalaryChangeStatus
{
    PendingApproval,
    Approved,
    Rejected,

    // Taken back by whoever raised it. Distinct from rejected: nobody refused it.
    Withdrawn,
}

// One change to what somebody is paid.
//
// A history, not a current figure: the salary in force today is derived from these
// rather than stored anywhere, so a raise signed off in April to start in July does
// not take effect the moment it is approved.
public class SalaryChange : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    // What they were on before, copied in when the change is raised.
    //
    // Stored rather than derived from the previous row, because a salary history is
    // read as a statement of what happened: deleting or correcting an earlier entry
    // must not silently rewrite what the next one says it replaced. Null on the
    // first entry — there was nothing before it.
    public decimal? PreviousAmount { get; set; }

    public SalaryPeriod? PreviousPeriod { get; set; }

    public decimal NewAmount { get; set; }

    // ISO 4217. Held per change rather than per employee so a transfer that moves
    // somebody onto another currency keeps both figures readable in their own terms.
    public string Currency { get; set; } = string.Empty;

    public SalaryPeriod Period { get; set; }

    public DateOnly EffectiveDate { get; set; }

    public SalaryChangeType ChangeType { get; set; }

    public string? Reason { get; set; }

    public SalaryChangeStatus Status { get; set; }

    public Guid? RequestedByUserId { get; set; }

    public DateTimeOffset? RequestedAt { get; set; }

    public Guid? DecidedByUserId { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    // The chain deciding it. Null for a starting salary, which has none.
    public Guid? ApprovalInstanceId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// What one employee's pay looks like right now: the figure in force, the next one
// agreed, and the one still being decided.
public sealed record CompensationView
{
    public SalaryChange? Current { get; init; }

    public SalaryChange? Upcoming { get; init; }

    public SalaryChange? Pending { get; init; }
}

public static class Compensation
{
    public const string SubjectType = "salary_change";

    public const int MonthsInAYear = 12;

    public static CompensationView ViewOf(
        IEnumerable<SalaryChange> changes, DateOnly today)
    {
        SalaryChange[] all = [.. changes];

        SalaryChange[] approved = [.. all
            .Where(change => change.Status == SalaryChangeStatus.Approved)
            .OrderBy(change => change.EffectiveDate)
            .ThenBy(change => change.CreatedAt)];

        return new CompensationView
        {
            Current = approved.LastOrDefault(change => change.EffectiveDate <= today),
            Upcoming = approved.FirstOrDefault(change => change.EffectiveDate > today),

            // At most one, enforced where a change is raised. FirstOrDefault rather
            // than SingleOrDefault so a row that slipped past that guard shows up on
            // the screen instead of throwing on every read of the record.
            Pending = all.FirstOrDefault(
                change => change.Status == SalaryChangeStatus.PendingApproval),
        };
    }

    // What actually happened to their pay, newest first. Refused and withdrawn
    // changes are left out: they are not part of what somebody has earned, and an
    // employee reading their own history should not find a raise that never was.
    public static IReadOnlyList<SalaryChange> History(IEnumerable<SalaryChange> changes) =>
        [.. changes
            .Where(change => change.Status == SalaryChangeStatus.Approved)
            .OrderByDescending(change => change.EffectiveDate)
            .ThenByDescending(change => change.CreatedAt)];

    public static bool CanWithdraw(SalaryChangeStatus status) =>
        status == SalaryChangeStatus.PendingApproval;

    public static SalaryChangeStatus StatusFor(ApprovalStatus status) => status switch
    {
        ApprovalStatus.Approved => SalaryChangeStatus.Approved,
        ApprovalStatus.Rejected => SalaryChangeStatus.Rejected,

        // A cancelled chain is a withdrawn request. The engine has one word for
        // "nobody is deciding this any more"; this module has two, and the one that
        // fits is the one that does not blame an approver.
        ApprovalStatus.Cancelled => SalaryChangeStatus.Withdrawn,

        // Draft, InProgress and Returned all mean nobody has finished deciding.
        _ => SalaryChangeStatus.PendingApproval,
    };

    public static decimal Yearly(decimal amount, SalaryPeriod period) =>
        period == SalaryPeriod.Monthly ? amount * MonthsInAYear : amount;

    public static decimal Monthly(decimal amount, SalaryPeriod period) =>
        period == SalaryPeriod.Yearly ? amount / MonthsInAYear : amount;
}
