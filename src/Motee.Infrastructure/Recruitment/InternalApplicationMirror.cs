using Microsoft.EntityFrameworkCore;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Keeps an employee's view of their own application level with the candidate record it
// was created from.
//
// The candidate is the truth: the hiring team works the shortlist, and an applicant who
// happens to be staff is on it like anybody else. This writes the summary they see back
// onto the internal application, so "where am I up to" does not need them to be shown
// the hiring team's board.
//
// Not an IApprovalObserver and not an event: it is one field derived from another in
// the same transaction, and a decision that commits while the thing it decides stays
// stale is the failure worth avoiding here.
internal sealed class InternalApplicationMirror(
    MoteeDbContext dbContext,
    TimeProvider timeProvider)
{
    // Call after the candidate's stage or status has changed and before saving, so both
    // land together.
    public async Task ReflectAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        InternalApplication? application = await dbContext.InternalApplications
            .FirstOrDefaultAsync(
                row => row.CandidateId == candidate.Id, cancellationToken);

        if (application is null || !InternalApplications.Mirrors(application.Status))
        {
            return;
        }

        InternalApplicationStatus next = InternalApplications.StatusFor(
            candidate.Stage, candidate.Status);

        if (application.Status == next)
        {
            return;
        }

        application.Status = next;
        application.UpdatedAt = timeProvider.GetUtcNow();
    }
}
