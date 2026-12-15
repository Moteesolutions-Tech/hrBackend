using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Tenancy;
using Motee.Domain.Attendance;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Api.Jobs;

// Asks people who are clocked in whether they are still there.
//
// The half of presence checking that was never built. The settings have carried
// an interval range, a response window and a miss threshold since the feature
// landed; the employee's screen polls for prompts and can answer one; the HR
// presence log reads them and works out inactive stretches. Nothing created a
// prompt. Outside the tests, no row has ever existed — so a company could switch
// presence checking on, see no error, and never be prompted.
//
// Every minute, because the shortest interval a company may configure is one
// minute and a sweep slower than that would quietly round it up.
public sealed class PresenceCheckJob(
    MoteeDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<PresenceCheckJob> logger)
{
    public const string RecurringId = "presence-check";

    // Not retried. A prompt is a question about this moment, and asking it late is
    // worse than not asking: the window would be judged against a trigger time that
    // has already passed. The next sweep is a minute away.
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        // Every tenant, because this runs on a worker that belongs to none.
        List<Guid> tenantIds = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Select(tenant => tenant.Id)
            .ToListAsync(cancellationToken);

        int issued = 0;

        foreach (Guid tenantId in tenantIds)
        {
            // Scoped per tenant so the global filter does the narrowing, rather than
            // every query here having to remember a tenant clause.
            using (AmbientTenant.Use(tenantId))
            {
                try
                {
                    issued += await SweepAsync(tenantId, cancellationToken);
                }
                catch (Exception exception)
                {
                    // One company's bad data must not stop the rest being asked.
                    logger.LogError(
                        exception, "Presence check failed for tenant {TenantId}.", tenantId);
                }
            }
        }

        // Only when something happened. This runs 1,440 times a day and almost every
        // run has nothing to say.
        if (issued > 0)
        {
            logger.LogInformation("Presence check issued {Issued} prompts.", issued);
        }
    }

    private async Task<int> SweepAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        PresenceCheckSettings? settings = await dbContext.PresenceCheckSettings
            .FirstOrDefaultAsync(cancellationToken);

        // Off until somebody turns it on. Prompting people at random to prove they
        // are at their desk is a decision a company makes deliberately.
        if (settings is null || !settings.Enabled)
        {
            return 0;
        }

        // The table already forbids these — ck_presence_check_interval and
        // ck_presence_check_window — so this should never fire. Checked anyway
        // because the alternative to a cheap guard here is a sweep that prompts
        // continuously if that constraint is ever relaxed, and this is the only
        // place that would notice.
        if (AttendancePolicies.Refusal(settings) != AttendancePolicyRefusal.None)
        {
            logger.LogWarning(
                "Presence check settings for tenant {TenantId} are not usable: {Refusal}.",
                tenantId,
                AttendancePolicies.Refusal(settings));

            return 0;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        TenantSettings? tenant = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(candidate => candidate.Id == tenantId)
            .Select(candidate => candidate.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        DateOnly today = TenantClock.DayOf(now, tenant?.TimeZoneId);

        // Yesterday too. A night shift that started before midnight is still clocked
        // in and still filed under the day it began.
        DateOnly yesterday = today.AddDays(-1);

        List<AttendanceRecord> open = await dbContext.AttendanceRecords
            .Where(record => (record.Date == today || record.Date == yesterday)
                && record.ClockInAt != null
                && record.ClockOutAt == null)
            .ToListAsync(cancellationToken);

        if (open.Count == 0)
        {
            return 0;
        }

        List<Guid> employeeIds = [.. open.Select(record => record.EmployeeId).Distinct()];

        List<PresencePrompt> existing = await dbContext.PresencePrompts
            .Where(prompt => employeeIds.Contains(prompt.EmployeeId)
                && (prompt.SessionDate == today || prompt.SessionDate == yesterday))
            .ToListAsync(cancellationToken);

        int issued = 0;
        bool changed = false;

        foreach (AttendanceRecord record in open)
        {
            List<PresencePrompt> theirs =
            [
                .. existing
                    .Where(prompt => prompt.EmployeeId == record.EmployeeId
                        && prompt.SessionDate == record.Date)
                    .OrderBy(prompt => prompt.TriggeredAt),
            ];

            // Close anything that ran out while nobody was looking.
            //
            // Until now only reading your own prompts did this, so a prompt for
            // somebody who never opened the app stayed pending for ever. That is not
            // just an untidy row: a pending prompt is exactly what stops the next one
            // being issued, so one unanswered question used to end the checking for
            // that person's whole shift.
            foreach (PresencePrompt lapsed in theirs
                .Where(prompt => AttendancePolicies.HasLapsed(prompt, now)))
            {
                lapsed.Outcome = PresencePromptOutcome.Missed;
                changed = true;
            }

            if (settings.PauseDuringBreaks
                && AttendanceRecords.StateOf(record) == ClockState.OnBreak)
            {
                continue;
            }

            // One at a time. Stacking them would deliver a stretch away from the desk
            // as a column of questions rather than as one missed answer, and the miss
            // threshold counts answers.
            if (theirs.Exists(prompt => prompt.Outcome == PresencePromptOutcome.Pending))
            {
                continue;
            }

            PresencePrompt? last = theirs.Count > 0 ? theirs[^1] : null;

            // From the last prompt, or from clocking in for the first of a stretch.
            // The seed keeps that stretch's due time steady between sweeps.
            DateTimeOffset since = last?.TriggeredAt ?? record.ClockInAt!.Value;
            Guid seed = last?.Id ?? record.Id;

            if (now < AttendancePolicies.NextPromptDueAt(settings, since, seed))
            {
                continue;
            }

            dbContext.PresencePrompts.Add(new PresencePrompt
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                EmployeeId = record.EmployeeId,
                SessionDate = record.Date,
                TriggeredAt = now,
                Outcome = PresencePromptOutcome.Pending,

                // Taken now rather than read when the prompt is judged, so shortening
                // the window later cannot turn somebody's open prompt into a miss.
                ResponseWindowSeconds = settings.ResponseWindowSeconds,
                CreatedAt = now,
            });

            issued++;
            changed = true;
        }

        if (changed)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return issued;
    }
}
