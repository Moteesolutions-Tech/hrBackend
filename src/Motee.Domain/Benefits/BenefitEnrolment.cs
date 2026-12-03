using Motee.Domain.Common;

namespace Motee.Domain.Benefits;

// Somebody's election of an optional benefit plan.
//
// Core cover stays derived from eligibility — automatic, and needing no row to prove
// it. An optional plan is a choice, and a choice has to be recorded or the Optional
// list is a menu nobody can order from.
//
// Dated and ended rather than deleted, because "cover from April to October" is the
// fact payroll needs, and a deleted election is cover somebody had and cannot evidence.
public class BenefitEnrolment : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public Guid PlanId { get; set; }

    // Which band of cover. Null where the plan has no levels to choose between.
    public Guid? CoverageLevelId { get; set; }

    public DateOnly StartDate { get; set; }

    // Open until the election is ended.
    public DateOnly? EndDate { get; set; }

    public Guid? EnrolledByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum BenefitEnrolmentRefusal
{
    None,

    // Core cover is automatic. Enrolling in it would write a row that changes nothing
    // and then disagrees with the eligibility rules the first time they move.
    PlanIsAutomatic,

    // The plan's own eligibility does not reach them: wrong employment type, or a
    // waiting period they have not served.
    NotEligible,

    // Already on it. Not an error worth failing a form over, but not a second row
    // either — payroll would deduct twice.
    AlreadyEnrolled,

    // A coverage level belonging to another plan, which would show cover nobody offers.
    WrongCoverageLevel,

    // An end date before the start, which describes nothing real.
    EndsBeforeItStarts,
}

public static class BenefitEnrolments
{
    // The election covering a day, or null. Dated, so a question about last year
    // resolves against the cover they actually had.
    public static BenefitEnrolment? CoveringOn(
        IEnumerable<BenefitEnrolment> enrolments,
        DateOnly on) =>
        enrolments
            .Where(enrolment =>
                enrolment.StartDate <= on
                && (enrolment.EndDate is null || enrolment.EndDate >= on))

            // Newest first, so a correction recorded later wins over the row it
            // replaced where two overlap.
            .OrderByDescending(enrolment => enrolment.StartDate)
            .FirstOrDefault();

    public static bool IsOpen(BenefitEnrolment enrolment) => enrolment.EndDate is null;
}
