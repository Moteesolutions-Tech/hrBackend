using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// The record of what was said to a candidate.
//
// There is no update and no delete here, and that is the design rather than an omission.
// A log you can rewrite answers "what do we say we said" instead of "what did we say", and
// the second is the only question worth keeping a log to answer — six weeks later when the
// candidate rings back, or if a rejection is ever challenged.
internal sealed class CandidateCommunicationService(
    MoteeDbContext dbContext,
    IRequestContext requestContext,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider) : ICandidateCommunicationService
{
    public async Task<IReadOnlyList<CandidateCommunicationDto>> ForCandidateAsync(
        Guid candidateId,
        CancellationToken cancellationToken = default)
    {
        List<CandidateCommunication> rows = await dbContext.CandidateCommunications
            .AsNoTracking()
            .Where(entry => entry.CandidateId == candidateId)
            .OrderByDescending(entry => entry.SaidOn)
            .ThenByDescending(entry => entry.LoggedAt)
            .ToListAsync(cancellationToken);

        return await DescribeAsync(rows, cancellationToken);
    }

    public async Task<CommunicationResult> LogAsync(
        LogCommunicationRequest request,
        CancellationToken cancellationToken = default)
    {
        List<Guid> wanted = [.. request.CandidateIds.Distinct()];

        DateOnly today = await TodayAsync(cancellationToken);
        DateOnly saidOn = request.SaidOn ?? today;

        CommunicationRefusal refusal = CandidateCommunications.Check(
            request.Body, request.Subject, saidOn, today, wanted.Count);

        if (refusal != CommunicationRefusal.None)
        {
            return CommunicationResult.Failed(refusal);
        }

        // One query for the whole list rather than one per candidate. Named back, because
        // a bulk log refused without saying which applicant was the problem leaves the
        // caller to find them by hand.
        HashSet<Guid> theirs =
        [
            .. await dbContext.Candidates
                .Where(candidate => wanted.Contains(candidate.Id))
                .Select(candidate => candidate.Id)
                .ToListAsync(cancellationToken),
        ];

        List<Guid> strangers = [.. wanted.Where(id => !theirs.Contains(id))];

        if (strangers.Count > 0)
        {
            return CommunicationResult.Failed(
                CommunicationRefusal.CandidateNotFound, strangers[0]);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        Guid? me = UserId();

        List<CandidateCommunication> written = [];

        foreach (Guid candidateId in wanted)
        {
            CandidateCommunication entry = new()
            {
                Id = Guid.NewGuid(),
                TenantId = currentTenant.TenantId ?? Guid.Empty,
                CandidateId = candidateId,
                Channel = request.Channel,
                Subject = CandidateCommunications.Tidy(request.Subject),
                Body = request.Body.Trim(),
                SaidOn = saidOn,

                // From the session, never from the request. The client carries a display
                // name on its own model; trusting it would mean a log whose author is
                // whatever the sender typed.
                LoggedByUserId = me,
                LoggedAt = now,
            };

            dbContext.CandidateCommunications.Add(entry);
            written.Add(entry);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return CommunicationResult.Ok(await DescribeAsync(written, cancellationToken));
    }

    private async Task<IReadOnlyList<CandidateCommunicationDto>> DescribeAsync(
        IReadOnlyList<CandidateCommunication> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        // Resolved on read rather than copied in on write. A name stored at the time would
        // be the one thing in the log that goes stale, and the author is a fact about the
        // account, not about the message.
        List<Guid> authors =
            [.. rows.Select(entry => entry.LoggedByUserId).OfType<Guid>().Distinct()];

        Dictionary<Guid, string> names = authors.Count == 0
            ? []
            : (await dbContext.Users
                .AsNoTracking()
                .Where(user => authors.Contains(user.Id))
                .Select(user => new { user.Id, user.FirstName, user.LastName })
                .ToListAsync(cancellationToken))
            .ToDictionary(
                user => user.Id,
                user => $"{user.FirstName} {user.LastName}".Trim());

        return
        [
            .. rows.Select(entry => new CandidateCommunicationDto
            {
                Id = entry.Id,
                CandidateId = entry.CandidateId,
                Channel = entry.Channel,
                Subject = entry.Subject,
                Body = entry.Body,
                SaidOn = entry.SaidOn,
                By = entry.LoggedByUserId is Guid author
                    ? names.GetValueOrDefault(author)
                    : null,
                LoggedAt = entry.LoggedAt,
            }),
        ];
    }

    private Guid? UserId() =>
        Guid.TryParse(requestContext.UserId, out Guid parsed) ? parsed : null;

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == currentTenant.TenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }
}
