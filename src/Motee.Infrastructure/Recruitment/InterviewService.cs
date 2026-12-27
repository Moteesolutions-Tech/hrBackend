using Microsoft.EntityFrameworkCore;
using Motee.Application.Recruitment;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Interviews.
//
// Clashes are reported, not refused. A panel member double-booked is usually a
// mistake, but sometimes it is a deliberate overlap somebody intends to sort
// out, and refusing outright leaves them unable to record the diary they
// already have. The warning rides on the response so the screen can show it.
internal sealed class InterviewService(
    MoteeDbContext dbContext,
    TimeProvider timeProvider) : IInterviewService
{
    public async Task<IReadOnlyList<InterviewDto>> ForCandidateAsync(
        Guid candidateId,
        CancellationToken cancellationToken = default) =>
        await DescribeAsync(
            await dbContext.Interviews
                .AsNoTracking()
                .Where(interview => interview.CandidateId == candidateId)
                .OrderBy(interview => interview.ScheduledAt)
                .ToListAsync(cancellationToken),
            cancellationToken);

    public async Task<IReadOnlyList<InterviewDto>> UpcomingAsync(
        Guid? vacancyId = null,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        IQueryable<Interview> source = dbContext.Interviews
            .AsNoTracking()
            .Where(interview => interview.Status == InterviewStatus.Scheduled
                && interview.ScheduledAt >= now);

        if (vacancyId is Guid id)
        {
            source = source.Where(interview => interview.VacancyId == id);
        }

        return await DescribeAsync(
            await source.OrderBy(interview => interview.ScheduledAt).ToListAsync(cancellationToken),
            cancellationToken);
    }

    public async Task<InterviewResult> ScheduleAsync(
        InterviewRequest request,
        CancellationToken cancellationToken = default)
    {
        if (Validate(request) is InterviewOutcome problem)
        {
            return InterviewResult.Failed(problem);
        }

        // Tracked, because booking the interview is what puts the candidate at
        // the Interview stage and that is saved with the interview below.
        Candidate? candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(found => found.Id == request.CandidateId, cancellationToken);

        if (candidate is null)
        {
            return InterviewResult.Failed(InterviewOutcome.CandidateNotFound);
        }

        // Somebody who pulled out counts here too. Arranging an interview with a
        // candidate who has withdrawn is the exact waste that one-way withdrawal caused:
        // the application said Withdrawn and the shortlist said nothing had changed.
        if (Candidates.IsOutOfTheRunning(candidate.Status))
        {
            return InterviewResult.Failed(InterviewOutcome.CandidateRejected);
        }

        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(
                found => found.Id == candidate.VacancyId, cancellationToken);

        DateTimeOffset now = timeProvider.GetUtcNow();

        Interview interview = new()
        {
            Id = Guid.NewGuid(),
            CandidateId = candidate.Id,
            VacancyId = candidate.VacancyId,
            Round = request.Round.Trim(),

            // Npgsql refuses a non-UTC offset on timestamptz, and a caller
            // sending their own local offset is the normal case.
            ScheduledAt = request.ScheduledAt.ToUniversalTime(),

            DurationMinutes = request.DurationMinutes,
            Mode = request.Mode,

            // The vacancy's standing panel rather than nobody, so an interview
            // is not booked with an empty room by default.
            Panel = [.. request.Panel ?? vacancy?.InterviewPanel ?? []],

            Location = request.Location?.Trim(),
            Status = InterviewStatus.Scheduled,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.Interviews.Add(interview);

        // A booked interview is what Interview means. Doing it here rather than
        // leaving the recruiter to drag the card afterwards is the whole point:
        // the two used to be separate calls, and a board left unmoved between
        // them is how a candidate goes missing.
        //
        // Rescheduling, completing and cancelling deliberately do not move
        // anybody. The stage records that an interview was arranged, which
        // stays true after it is moved or called off.
        if (await StageAdvance.ToAsync(
                dbContext, candidate, CandidateStage.Interview, cancellationToken)
            is var refusal
            && refusal != MoveRefusal.None)
        {
            return InterviewResult.Failed(InterviewOutcome.StageRefused);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return InterviewResult.Ok(
            (await DescribeAsync([interview], cancellationToken))[0] with
            {
                CandidateStage = candidate.Stage,
            });
    }

    public async Task<InterviewResult> RescheduleAsync(
        Guid id,
        InterviewRequest request,
        CancellationToken cancellationToken = default)
    {
        Interview? interview = await FindAsync(id, cancellationToken);

        if (interview is null)
        {
            return InterviewResult.Failed(InterviewOutcome.NotFound);
        }

        if (Validate(request) is InterviewOutcome problem)
        {
            return InterviewResult.Failed(problem);
        }

        // A cancelled or completed interview is history. Moving it would
        // rewrite what happened rather than change what is going to.
        if (!Interviews.CanCancel(interview.Status))
        {
            return InterviewResult.Failed(InterviewOutcome.NotScheduled);
        }

        interview.Round = request.Round.Trim();
        interview.ScheduledAt = request.ScheduledAt.ToUniversalTime();
        interview.DurationMinutes = request.DurationMinutes;
        interview.Mode = request.Mode;
        interview.Location = request.Location?.Trim();
        interview.UpdatedAt = timeProvider.GetUtcNow();

        if (request.Panel is not null)
        {
            interview.Panel = [.. request.Panel];
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return InterviewResult.Ok((await DescribeAsync([interview], cancellationToken))[0]);
    }

    public Task<InterviewResult> CompleteAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(id, InterviewStatus.Completed, cancellationToken);

    public Task<InterviewResult> CancelAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(id, InterviewStatus.Cancelled, cancellationToken);

    // ── internals ───────────────────────────────────────────────────────────

    private async Task<InterviewResult> TransitionAsync(
        Guid id,
        InterviewStatus to,
        CancellationToken cancellationToken)
    {
        Interview? interview = await FindAsync(id, cancellationToken);

        if (interview is null)
        {
            return InterviewResult.Failed(InterviewOutcome.NotFound);
        }

        if (!Interviews.CanCancel(interview.Status))
        {
            return InterviewResult.Failed(InterviewOutcome.NotScheduled);
        }

        interview.Status = to;
        interview.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return InterviewResult.Ok((await DescribeAsync([interview], cancellationToken))[0]);
    }

    private Task<Interview?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.Interviews.FirstOrDefaultAsync(
            interview => interview.Id == id, cancellationToken);

    private static InterviewOutcome? Validate(InterviewRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Round))
        {
            return InterviewOutcome.RoundRequired;
        }

        return request.DurationMinutes < 1 ? InterviewOutcome.DurationNotPositive : null;
    }

    private async Task<IReadOnlyList<InterviewDto>> DescribeAsync(
        IReadOnlyList<Interview> interviews,
        CancellationToken cancellationToken)
    {
        if (interviews.Count == 0)
        {
            return [];
        }

        List<Guid> candidateIds =
        [
            .. interviews.Select(interview => interview.CandidateId).Distinct(),
        ];

        Dictionary<Guid, string> candidates = await dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => candidateIds.Contains(candidate.Id))
            .ToDictionaryAsync(
                candidate => candidate.Id,
                candidate => candidate.FirstName + " " + candidate.LastName,
                cancellationToken);

        List<Guid> vacancyIds =
        [
            .. interviews.Select(interview => interview.VacancyId).Distinct(),
        ];

        Dictionary<Guid, string> titles = await dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancyIds.Contains(vacancy.Id))
            .ToDictionaryAsync(
                vacancy => vacancy.Id,
                vacancy => vacancy.PositionTitle,
                cancellationToken);

        // Everything in the diary around these, so the clash check can run in
        // memory — the panel is jsonb, which the query translator cannot look
        // inside, so overlapping panels cannot be found in SQL.
        DateTimeOffset from = interviews.Min(interview => interview.ScheduledAt).AddDays(-1);
        DateTimeOffset to = interviews.Max(Interviews.EndOf).AddDays(1);

        List<Interview> nearby = await dbContext.Interviews
            .AsNoTracking()
            .Where(interview => interview.Status == InterviewStatus.Scheduled
                && interview.ScheduledAt >= from
                && interview.ScheduledAt <= to)
            .ToListAsync(cancellationToken);

        List<Guid> panelIds =
        [
            .. interviews.SelectMany(interview => interview.Panel)
                .Concat(nearby.SelectMany(interview => interview.Panel))
                .Distinct(),
        ];

        Dictionary<Guid, string> people = panelIds.Count == 0
            ? []
            : await dbContext.Employees
                .AsNoTracking()
                .Where(employee => panelIds.Contains(employee.Id))
                .ToDictionaryAsync(
                    employee => employee.Id,
                    employee => employee.FirstName + " " + employee.LastName,
                    cancellationToken);

        return
        [
            .. interviews.Select(interview => new InterviewDto
            {
                Id = interview.Id,
                CandidateId = interview.CandidateId,
                CandidateName = candidates.GetValueOrDefault(interview.CandidateId) ?? "Unknown",
                VacancyId = interview.VacancyId,
                VacancyTitle = titles.GetValueOrDefault(interview.VacancyId),
                Round = interview.Round,
                ScheduledAt = interview.ScheduledAt,
                DurationMinutes = interview.DurationMinutes,
                Mode = interview.Mode,
                Panel = [.. interview.Panel],
                PanelNames =
                [
                    .. interview.Panel
                        .Select(member => people.GetValueOrDefault(member))
                        .OfType<string>(),
                ],
                Location = interview.Location,
                Status = interview.Status,

                // Named, not counted. "Cara Okafor is already booked" is
                // something somebody can act on; "1 clash" is not.
                Clashes =
                [
                    .. nearby
                        .Where(other => Interviews.Clashes(interview, other))
                        .SelectMany(other => other.Panel.Intersect(interview.Panel))
                        .Distinct()
                        .Select(member => people.GetValueOrDefault(member))
                        .OfType<string>(),
                ],
            }),
        ];
    }
}
