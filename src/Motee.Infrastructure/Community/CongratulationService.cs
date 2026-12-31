using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Community;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Community;
using Motee.Domain.Notifications;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Community;

internal sealed class CongratulationService(
    MoteeDbContext dbContext,
    ICurrentEmployee currentEmployee,
    IRequestContext requestContext,
    ICurrentTenant currentTenant,
    INotificationService notifications,
    TimeProvider timeProvider) : ICongratulationService
{
    public async Task<IReadOnlyList<CongratulationTallyDto>> TallyAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default)
    {
        Guid? me = await currentEmployee.IdAsync(cancellationToken);

        List<Congratulation> sent = await dbContext.Congratulations
            .AsNoTracking()
            .Where(note => note.OccasionOn >= from && note.OccasionOn <= to)
            .ToListAsync(cancellationToken);

        if (sent.Count == 0)
        {
            return [];
        }

        Dictionary<Guid, string> names = await NamesOfAsync(
            [.. sent.Select(note => note.FromEmployeeId).Distinct()], cancellationToken);

        // Grouped in memory rather than in SQL: a window is a month of celebrations at a
        // few dozen rows, and grouping by four columns to then resolve names per group
        // is more query than the data deserves.
        return
        [
            .. sent
                .GroupBy(note => (note.PersonEmployeeId, note.Occasion, note.OccasionOn))
                .Select(group => new CongratulationTallyDto
                {
                    OccasionKey = Domain.Community.Celebrations.KeyOf(
                        group.Key.Occasion, group.Key.PersonEmployeeId, group.Key.OccasionOn),
                    PersonEmployeeId = group.Key.PersonEmployeeId,
                    Occasion = group.Key.Occasion,
                    OccasionOn = group.Key.OccasionOn,
                    Count = group.Count(),
                    Mine = me is Guid self && group.Any(note => note.FromEmployeeId == self),
                    From =
                    [
                        .. group
                            .Select(note => names.GetValueOrDefault(note.FromEmployeeId))
                            .Where(name => name is not null)
                            .Select(name => name!)
                            .Order(StringComparer.Ordinal),
                    ],
                })
                .OrderBy(tally => tally.OccasionOn)
                .ThenBy(tally => tally.OccasionKey, StringComparer.Ordinal),
        ];
    }

    public async Task<CongratulationResult> SendAsync(
        CongratulationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return CongratulationResult.Failed(CongratulationOutcome.NoEmployeeRecord);
        }

        if (request.PersonEmployeeId == me)
        {
            return CongratulationResult.Failed(CongratulationOutcome.NotYourOwnOccasion);
        }

        if (request.Message is { Length: > Domain.Community.Celebrations.LongestMessage })
        {
            return CongratulationResult.Failed(CongratulationOutcome.MessageTooLong);
        }

        bool exists = await dbContext.Employees
            .AnyAsync(employee => employee.Id == request.PersonEmployeeId, cancellationToken);

        if (!exists)
        {
            return CongratulationResult.Failed(CongratulationOutcome.PersonNotFound);
        }

        // Against the tenant's own day. A birthday in Lagos starts an hour before UTC
        // says it does, and refusing the first hour of it as "not yet" would be refusing
        // the one moment somebody wanted to send it.
        DateOnly today = TenantClock.DayOf(
            timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

        if (request.OccasionOn > today)
        {
            return CongratulationResult.Failed(CongratulationOutcome.NotYet);
        }

        bool already = await dbContext.Congratulations.AnyAsync(
            note => note.PersonEmployeeId == request.PersonEmployeeId
                && note.Occasion == request.Occasion
                && note.OccasionOn == request.OccasionOn
                && note.FromEmployeeId == me,
            cancellationToken);

        if (already)
        {
            return CongratulationResult.Failed(CongratulationOutcome.AlreadySent);
        }

        dbContext.Congratulations.Add(new Congratulation
        {
            Id = Guid.NewGuid(),
            PersonEmployeeId = request.PersonEmployeeId,
            Occasion = request.Occasion,
            OccasionOn = request.OccasionOn,
            FromEmployeeId = me,
            FromUserId = UserId(),
            Message = Trimmed(request.Message),
            CreatedAt = timeProvider.GetUtcNow(),
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        // Told after the save. A greeting that rang a bell and then failed to record
        // itself would leave the sender's button unclicked and the recipient unable to
        // find what they were told about.
        await TellAsync(me, request, cancellationToken);

        IReadOnlyList<CongratulationTallyDto> tallies = await TallyAsync(
            request.OccasionOn, request.OccasionOn, cancellationToken);

        string key = Domain.Community.Celebrations.KeyOf(
            request.Occasion, request.PersonEmployeeId, request.OccasionOn);

        return CongratulationResult.Ok(
            tallies.First(tally => string.Equals(tally.OccasionKey, key, StringComparison.Ordinal)));
    }

    private async Task TellAsync(
        Guid from,
        CongratulationRequest request,
        CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return;
        }

        List<Guid> theirs = await PortalUsers.AccountsOfAsync(
            dbContext, request.PersonEmployeeId, cancellationToken);

        if (theirs.Count == 0)
        {
            return;
        }

        Dictionary<Guid, string> names = await NamesOfAsync([from], cancellationToken);
        string sender = names.GetValueOrDefault(from) ?? "A colleague";
        string occasion = Domain.Community.Celebrations.Describe(request.Occasion);

        foreach (Guid userId in theirs)
        {
            await notifications.RaiseAsync(
                new RaiseNotificationRequest
                {
                    TenantId = tenantId,
                    UserId = userId,
                    Kind = NotificationKind.Congratulated,
                    Severity = NotificationSeverity.Info,
                    Title = $"{sender} sent you congratulations",
                    Body = string.IsNullOrWhiteSpace(request.Message)
                        ? $"On your {occasion}."
                        : $"On your {occasion}: \u201c{request.Message!.Trim()}\u201d",
                    Href = ClientRoutes.MyCommunity,
                    SubjectType = "congratulation",

                    // The sender, not the occasion. Keyed on the occasion, the second
                    // colleague to send one would be swallowed as a duplicate of the
                    // first — fourteen people congratulating somebody is fourteen
                    // greetings, and the one thing this must not do is drop thirteen.
                    SubjectId = from,
                },
                cancellationToken);
        }
    }

    private async Task<Dictionary<Guid, string>> NamesOfAsync(
        IReadOnlyCollection<Guid> employeeIds,
        CancellationToken cancellationToken) =>
        employeeIds.Count == 0
            ? []
            : await dbContext.Employees
                .AsNoTracking()
                .Where(employee => employeeIds.Contains(employee.Id))
                .ToDictionaryAsync(
                    employee => employee.Id,
                    employee => employee.FirstName + " " + employee.LastName,
                    cancellationToken);

    private async Task<string?> ZoneAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return settings?.TimeZoneId;
    }

    private Guid? UserId() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
