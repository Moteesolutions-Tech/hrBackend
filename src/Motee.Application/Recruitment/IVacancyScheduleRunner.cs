namespace Motee.Application.Recruitment;

// Vacancies going live, and closing, on their own dates.
//
// Both halves run through the ordinary publish and close paths rather than writing a
// status. A scheduled publish that skipped the checks would put a role with no job
// description and no hiring manager in front of applicants — the two things the manual
// publish refuses — and a company with a sign-off chain would find the chain bypassed by
// anybody who set a date instead of pressing the button.
public interface IVacancyScheduleRunner
{
    Task<VacancyScheduleRunResult> RunDueAsync(
        DateOnly today,
        CancellationToken cancellationToken = default);
}

public sealed record VacancyScheduleRunResult
{
    public int Published { get; init; }

    public int Closed { get; init; }

    // Due, and refused by the same checks a manual publish applies. The date stays and is
    // retried, because all of them are fixable; the reason is written to the vacancy so
    // the screen can say which rather than leaving a draft that looks unscheduled.
    public int Refused { get; init; }
}
