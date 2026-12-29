using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Vacancies going live, and closing, on their own dates, for one company.
//
// Both halves go through the ordinary publish and close paths rather than writing a
// status directly. That is the whole design: a scheduled publish refuses exactly what a
// manual one refuses — nothing to read, nobody answerable, a closing date already passed,
// and a draft the company's own chain has not signed off. A job that wrote
// Status = Open itself would be a way to put an unapproved, unreadable role in front of
// applicants by setting a date instead of pressing a button.
internal sealed class VacancyScheduleRunner(
    MoteeDbContext dbContext,
    IVacancyService vacancies,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider,
    ILogger<VacancyScheduleRunner> logger) : IVacancyScheduleRunner
{
    public async Task<VacancyScheduleRunResult> RunDueAsync(
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is null)
        {
            // Nothing resolved a company, so there is nothing to do. The caller makes the
            // tenant ambient before calling; this says so rather than running a query the
            // filter will empty.
            return new VacancyScheduleRunResult();
        }

        int published = 0;
        int refused = 0;

        // Read as a list first, because both loops below call services that track and
        // save their own entities — iterating a live query while something else writes to
        // the same context is how a half-finished sweep happens.
        List<Vacancy> dueToPublish = await dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancy.ScheduledPublishAt != null
                && vacancy.ScheduledPublishAt <= today
                && (vacancy.Status == VacancyStatus.Draft
                    || vacancy.Status == VacancyStatus.Approved))
            .ToListAsync(cancellationToken);

        foreach (Vacancy vacancy in dueToPublish)
        {
            // Re-checked in memory against the same rule the tests hold, so the SQL above
            // and the decision cannot drift apart.
            if (!VacancyPostings.IsDueToPublish(vacancy, today))
            {
                continue;
            }

            VacancyResult result = await vacancies.PublishAsync(vacancy.Id, cancellationToken);

            if (result.Succeeded)
            {
                published++;
                continue;
            }

            refused++;

            await RecordFailureAsync(vacancy.Id, Explain(result.Outcome), cancellationToken);

            logger.LogWarning(
                "Vacancy {VacancyId} was due to publish on {DueOn} and was refused: "
                    + "{Outcome}.",
                vacancy.Id,
                vacancy.ScheduledPublishAt,
                result.Outcome);
        }

        int closed = await CloseDueAsync(today, cancellationToken);

        return new VacancyScheduleRunResult
        {
            Published = published,
            Closed = closed,
            Refused = refused,
        };
    }

    private async Task<int> CloseDueAsync(DateOnly today, CancellationToken cancellationToken)
    {
        List<Vacancy> candidates = await dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancy.AutoCloseOnExpiry && vacancy.ExpiryDate != null)
            .ToListAsync(cancellationToken);

        int closed = 0;

        foreach (Vacancy vacancy in candidates)
        {
            if (!VacancyPostings.IsDueToClose(vacancy, today))
            {
                continue;
            }

            VacancyResult result = await vacancies.CloseAsync(
                vacancy.Id, cancellationToken: cancellationToken);

            if (result.Succeeded)
            {
                closed++;
            }
            else
            {
                // Nothing to retry and nothing to record: the close path refuses only on
                // a status that has already stopped recruiting, which IsDueToClose has
                // just ruled out. Logged because reaching here means one of the two is
                // wrong.
                logger.LogWarning(
                    "Vacancy {VacancyId} was past its closing date and could not be "
                        + "closed: {Outcome}.",
                    vacancy.Id,
                    result.Outcome);
            }
        }

        return closed;
    }

    // Written on its own, with the row re-read, because PublishAsync has already saved
    // and detached whatever it was working with.
    private async Task RecordFailureAsync(
        Guid vacancyId,
        string reason,
        CancellationToken cancellationToken)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .FirstOrDefaultAsync(row => row.Id == vacancyId, cancellationToken);

        if (vacancy is null)
        {
            return;
        }

        vacancy.ScheduledPublishFailure = reason;
        vacancy.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    // Written for whoever opens the vacancy wondering why it is still a draft, so each
    // one names the thing to go and fix.
    private static string Explain(VacancyOutcome outcome) => outcome switch
    {
        VacancyOutcome.JobDescriptionRequired =>
            "Not published: applicants would have nothing to read. Add a job description.",

        VacancyOutcome.HiringManagerRequired =>
            "Not published: nobody is assigned to own this hire. Name a hiring manager.",

        VacancyOutcome.ExpiryBeforeToday =>
            "Not published: the closing date has already passed. Move it or clear it.",

        VacancyOutcome.NotApproved =>
            "Not published: this still needs sign-off. Send it for approval.",

        VacancyOutcome.NotInThatState =>
            "Not published: the vacancy is no longer a draft awaiting publication.",

        _ => "Not published. Open the vacancy to see what is missing.",
    };
}
