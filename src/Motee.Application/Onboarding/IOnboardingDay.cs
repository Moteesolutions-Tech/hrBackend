using Motee.Domain.Employees;
using Motee.Domain.Organisation;

namespace Motee.Application.Onboarding;

// What changes about a joiner when the day turns.
//
// Two facts were derivable from a date and derived by nobody: which milestone somebody
// is at, and whether they have started work. Every onboarding record was created at
// PreBoarding and moved only by hand, and nothing anywhere moved a new hire from
// Onboarded to Active — so a person at their desk for a fortnight read as not employed,
// and every figure that counts people left them out.
//
// Separate from IOnboardingService because it is not a request anybody makes. It is the
// company's day advancing, run once per tenant in that company's own time zone.
public interface IOnboardingDay
{
    // The date is passed in rather than asked for. The job runs on a worker that belongs
    // to no company and walks all of them, so which day it is is a question with a
    // different answer each time round the loop.
    Task<OnboardingDayResult> AdvanceAsync(
        DateOnly today,
        CancellationToken cancellationToken = default);

    // The status rule for one person, at the moment they are written, in the current
    // company's own today. Null when the calendar has nothing to say about them.
    //
    // Here rather than inlined at the call site because whether a company runs probation
    // for this kind of employment is a lookup, and one rule read from two places is one
    // place where they can come to disagree.
    //
    // Returns the status instead of writing it: the caller is mid-transaction with the
    // employee in hand, and a second service saving underneath it is how half a create
    // ends up committed.
    Task<EmployeeStatus?> StatusForAsync(
        EmployeeStatus status,
        DateOnly? startDate,
        EmploymentType? employmentType,
        CancellationToken cancellationToken = default);
}

public sealed record OnboardingDayResult
{
    // Records whose milestone the calendar moved. Excludes the ones somebody has moved
    // by hand, which the job leaves alone.
    public required int StagesMoved { get; init; }

    // People whose first day has come or passed, moved off Pending or Onboarded.
    public required int Started { get; init; }
}
