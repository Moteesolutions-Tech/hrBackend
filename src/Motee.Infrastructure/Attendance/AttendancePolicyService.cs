using Microsoft.EntityFrameworkCore;
using Motee.Application.Attendance;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Domain.Attendance;
using Motee.Domain.Authorization;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Attendance;

// What lateness costs, whether people are prompted to confirm they are still working,
// and what came of those prompts.
//
// Both settings read back as defaults rather than nothing for a company that has never
// opened the screen. An empty response would render the form blank instead of showing
// what currently applies — and "nothing is configured" is itself a configuration worth
// displaying.
internal sealed class AttendancePolicyService(
    MoteeDbContext dbContext,
    EmployeeReach reach,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    TimeProvider timeProvider) : IAttendancePolicyService
{
    public async Task<DeductionPolicyDto> DeductionPolicyAsync(
        CancellationToken cancellationToken = default)
    {
        AttendanceDeductionPolicy? policy = await dbContext.AttendanceDeductionPolicies
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        return policy is null ? Defaults() : Describe(policy);
    }

    public async Task<AttendancePolicyResult<DeductionPolicyDto>> SaveDeductionPolicyAsync(
        DeductionPolicyRequest request,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return AttendancePolicyResult<DeductionPolicyDto>.Failed(
                AttendancePolicyOutcome.NotFound);
        }

        DeductionRule late = Rule(request.Late);
        DeductionRule absence = Rule(request.Absence);
        DeductionRule early = Rule(request.EarlyDeparture);

        if (AttendancePolicies.Refusal(request.GraceMinutes, late, absence, early)
            is AttendancePolicyRefusal refusal
            && refusal != AttendancePolicyRefusal.None)
        {
            return AttendancePolicyResult<DeductionPolicyDto>.Refused(refusal);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        AttendanceDeductionPolicy? policy = await dbContext.AttendanceDeductionPolicies
            .FirstOrDefaultAsync(cancellationToken);

        if (policy is null)
        {
            policy = new AttendanceDeductionPolicy
            {
                Id = Guid.NewGuid(),

                // Set explicitly, like every other write that may run before a tenant
                // is current.
                TenantId = tenantId,
                CreatedAt = now,
            };

            dbContext.AttendanceDeductionPolicies.Add(policy);
        }

        policy.GraceMinutes = request.GraceMinutes;
        policy.Currency = Trimmed(request.Currency)?.ToUpperInvariant();
        policy.Late = late;
        policy.Absence = absence;
        policy.EarlyDeparture = early;
        policy.UpdatedByUserId = CurrentUser();
        policy.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return AttendancePolicyResult<DeductionPolicyDto>.Ok(Describe(policy));
    }

    public async Task<PresenceSettingsDto> PresenceSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        PresenceCheckSettings? settings = await dbContext.PresenceCheckSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        return settings is null ? PresenceDefaults() : Describe(settings);
    }

    public async Task<AttendancePolicyResult<PresenceSettingsDto>> SavePresenceSettingsAsync(
        PresenceSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return AttendancePolicyResult<PresenceSettingsDto>.Failed(
                AttendancePolicyOutcome.NotFound);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        PresenceCheckSettings? settings = await dbContext.PresenceCheckSettings
            .FirstOrDefaultAsync(cancellationToken);

        bool isNew = settings is null;

        settings ??= new PresenceCheckSettings
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CreatedAt = now,
        };

        settings.Enabled = request.Enabled;
        settings.IntervalMinMinutes = request.IntervalMinMinutes;
        settings.IntervalMaxMinutes = request.IntervalMaxMinutes;
        settings.ResponseWindowSeconds = request.ResponseWindowSeconds;
        settings.MissThreshold = request.MissThreshold;
        settings.PauseDuringBreaks = request.PauseDuringBreaks;

        // Validated after the values are on the entity, so the rule reads the same
        // object the database will hold rather than a parallel copy of the request.
        if (AttendancePolicies.Refusal(settings) is AttendancePolicyRefusal refusal
            && refusal != AttendancePolicyRefusal.None)
        {
            return AttendancePolicyResult<PresenceSettingsDto>.Refused(refusal);
        }

        settings.UpdatedByUserId = CurrentUser();
        settings.UpdatedAt = now;

        if (isNew)
        {
            dbContext.PresenceCheckSettings.Add(settings);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return AttendancePolicyResult<PresenceSettingsDto>.Ok(Describe(settings));
    }

    // ── prompts ─────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<PresencePromptDto>> MyPromptsAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        List<PresencePrompt> prompts = await dbContext.PresencePrompts
            .Where(prompt => prompt.EmployeeId == employeeId
                && prompt.Outcome == PresencePromptOutcome.Pending)
            .OrderBy(prompt => prompt.TriggeredAt)
            .ToListAsync(cancellationToken);

        bool changed = false;

        foreach (PresencePrompt prompt in prompts)
        {
            // Closed on the way out, because nothing else will go back and do it. A
            // prompt nobody closed sits pending for ever and keeps its stretch out of
            // both the active and the inactive column — the day then adds up to less
            // than it was.
            if (AttendancePolicies.HasLapsed(prompt, now))
            {
                prompt.Outcome = PresencePromptOutcome.Missed;
                changed = true;
            }
        }

        if (changed)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return
        [
            .. prompts
                .Where(prompt => prompt.Outcome == PresencePromptOutcome.Pending)
                .Select(prompt => Describe(prompt, null)),
        ];
    }

    public async Task<AttendancePolicyResult<PresencePromptDto>> RespondAsync(
        Guid employeeId,
        Guid promptId,
        CancellationToken cancellationToken = default)
    {
        PresencePrompt? prompt = await dbContext.PresencePrompts
            .FirstOrDefaultAsync(candidate => candidate.Id == promptId, cancellationToken);

        if (prompt is null)
        {
            return AttendancePolicyResult<PresencePromptDto>.Failed(
                AttendancePolicyOutcome.NotFound);
        }

        // Somebody else's prompt. Not a permission question — nobody holds a permission
        // to answer for another person, because the answer is the evidence.
        if (prompt.EmployeeId != employeeId)
        {
            return AttendancePolicyResult<PresencePromptDto>.Failed(
                AttendancePolicyOutcome.NotYours);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        if (prompt.Outcome != PresencePromptOutcome.Pending)
        {
            return AttendancePolicyResult<PresencePromptDto>.Failed(
                AttendancePolicyOutcome.AlreadyClosed);
        }

        // Past its window. Recorded as missed rather than silently accepted, so the
        // screen says the prompt expired instead of appearing to take a late answer.
        if (AttendancePolicies.HasLapsed(prompt, now))
        {
            prompt.Outcome = PresencePromptOutcome.Missed;

            await dbContext.SaveChangesAsync(cancellationToken);

            return AttendancePolicyResult<PresencePromptDto>.Failed(
                AttendancePolicyOutcome.AlreadyClosed);
        }

        prompt.Outcome = PresencePromptOutcome.Confirmed;
        prompt.RespondedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return AttendancePolicyResult<PresencePromptDto>.Ok(Describe(prompt, null));
    }

    public async Task<IReadOnlyList<PresenceDayDto>> LogAsync(
        Viewer viewer,
        DateOnly? on = null,
        CancellationToken cancellationToken = default)
    {
        DateOnly day = on ?? await TodayAsync(cancellationToken);

        IQueryable<PresencePrompt> source = dbContext.PresencePrompts
            .AsNoTracking()
            .Where(prompt => prompt.SessionDate == day);

        // A presence log is a record of who was at their desk, which is as much a fact
        // about people as their attendance — so it is narrowed like one.
        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.IdsOf(viewer);
            source = source.Where(prompt => reachable.Contains(prompt.EmployeeId));
        }

        List<PresencePrompt> prompts = await source
            .OrderBy(prompt => prompt.TriggeredAt)
            .ToListAsync(cancellationToken);

        if (prompts.Count == 0)
        {
            return [];
        }

        int threshold = (await dbContext.PresenceCheckSettings
            .AsNoTracking()
            .Select(settings => (int?)settings.MissThreshold)
            .FirstOrDefaultAsync(cancellationToken)) ?? 2;

        List<Guid> employeeIds = [.. prompts.Select(prompt => prompt.EmployeeId).Distinct()];

        Dictionary<Guid, string> names = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .ToDictionaryAsync(
                employee => employee.Id,
                employee => $"{employee.FirstName} {employee.LastName}",
                cancellationToken);

        List<PresenceDayDto> log = [];

        foreach (Guid employeeId in employeeIds)
        {
            List<PresencePrompt> theirs =
                [.. prompts.Where(prompt => prompt.EmployeeId == employeeId)];

            int longestRun = 0;
            int run = 0;

            // In trigger order, because a run is consecutive in time. Counted here
            // rather than in SQL: it is a sequence question, and the rows for one
            // person on one day are a handful.
            foreach (PresencePrompt prompt in theirs)
            {
                if (prompt.Outcome == PresencePromptOutcome.Missed)
                {
                    run++;
                    longestRun = Math.Max(longestRun, run);
                }
                else
                {
                    run = 0;
                }
            }

            log.Add(new PresenceDayDto
            {
                EmployeeId = employeeId,
                EmployeeName = names.GetValueOrDefault(employeeId),
                SessionDate = day,
                TotalPrompts = theirs.Count,
                Confirmed = theirs.Count(
                    prompt => prompt.Outcome == PresencePromptOutcome.Confirmed),
                Missed = theirs.Count(
                    prompt => prompt.Outcome == PresencePromptOutcome.Missed),
                Pending = theirs.Count(
                    prompt => prompt.Outcome == PresencePromptOutcome.Pending),
                LongestMissedRun = longestRun,
                LoggedInactive = AttendancePolicies.IsInactiveRun(longestRun, threshold),
            });
        }

        return [.. log.OrderBy(row => row.EmployeeName)];
    }

    // ── shared ──────────────────────────────────────────────────────────────

    private static DeductionRule Rule(DeductionRuleDto? rule) =>
        rule is null
            ? new DeductionRule()
            : new DeductionRule
            {
                Enabled = rule.Enabled,
                Basis = rule.Basis,
                Amount = rule.Amount,
            };

    private static DeductionPolicyDto Defaults() => new()
    {
        GraceMinutes = 10,
        Currency = null,
        Late = Describe(new DeductionRule()),
        Absence = Describe(new DeductionRule()),
        EarlyDeparture = Describe(new DeductionRule()),
        Saved = false,
    };

    private static PresenceSettingsDto PresenceDefaults() => new()
    {
        // Off until somebody turns it on. Prompting people at random to prove they are
        // at their desk is a decision a company makes deliberately.
        Enabled = false,
        IntervalMinMinutes = 15,
        IntervalMaxMinutes = 30,
        ResponseWindowSeconds = 60,
        MissThreshold = 2,
        PauseDuringBreaks = true,
        Saved = false,
    };

    private static DeductionRuleDto Describe(DeductionRule rule) => new()
    {
        Enabled = rule.Enabled,
        Basis = rule.Basis,
        Amount = rule.Amount,
    };

    private static DeductionPolicyDto Describe(AttendanceDeductionPolicy policy) => new()
    {
        GraceMinutes = policy.GraceMinutes,
        Currency = policy.Currency,
        Late = Describe(policy.Late),
        Absence = Describe(policy.Absence),
        EarlyDeparture = Describe(policy.EarlyDeparture),
        Saved = true,
        UpdatedAt = policy.UpdatedAt,
    };

    private static PresenceSettingsDto Describe(PresenceCheckSettings settings) => new()
    {
        Enabled = settings.Enabled,
        IntervalMinMinutes = settings.IntervalMinMinutes,
        IntervalMaxMinutes = settings.IntervalMaxMinutes,
        ResponseWindowSeconds = settings.ResponseWindowSeconds,
        MissThreshold = settings.MissThreshold,
        PauseDuringBreaks = settings.PauseDuringBreaks,
        Saved = true,
        UpdatedAt = settings.UpdatedAt,
    };

    private static PresencePromptDto Describe(PresencePrompt prompt, string? employeeName) => new()
    {
        Id = prompt.Id,
        EmployeeId = prompt.EmployeeId,
        EmployeeName = employeeName,
        SessionDate = prompt.SessionDate,
        TriggeredAt = prompt.TriggeredAt,
        RespondedAt = prompt.RespondedAt,
        Outcome = prompt.Outcome,
        ResponseWindowSeconds = prompt.ResponseWindowSeconds,

        // Given rather than left to the client, so a countdown cannot disagree with the
        // server about when the prompt closed.
        ExpiresAt = prompt.TriggeredAt.AddSeconds(Math.Max(0, prompt.ResponseWindowSeconds)),
    };

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }
}
