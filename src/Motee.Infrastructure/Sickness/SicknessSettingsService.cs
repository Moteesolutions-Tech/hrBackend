using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Sickness;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Sickness;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// A company's own absence rules.
//
// The row is created on first save rather than at registration, and the read falls back
// to BradfordSettings.Default when there is none. That is the one place in this codebase
// where a fallback is right: these are not a company's content, they are the product's
// own rules, and the defaults here and the defaults the calculation uses are the same
// object. Seeding a row per tenant would mean the same numbers in two places, and the
// day the product's default changed every company would keep the old one.
internal sealed class SicknessSettingsService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    Application.Files.IFileUploadService fileStorage,
    TimeProvider timeProvider) : ISicknessSettingsService
{
    public async Task<SicknessSettingsDto> SettingsAsync(
        CancellationToken cancellationToken = default) =>
        Describe(await StoredAsync(cancellationToken));

    public async Task<SicknessSettingsResult> SaveSettingsAsync(
        SicknessSettingsDto settings,
        CancellationToken cancellationToken = default)
    {
        SicknessSettingsRefusal refusal = SicknessPolicies.Check(
            settings.Bradford.WindowWeeks,
            settings.Bradford.Thresholds,
            settings.LongTermDays,
            settings.OhTriggerDays,
            settings.RetentionMonths);

        if (refusal != SicknessSettingsRefusal.None)
        {
            return SicknessSettingsResult.Refused(refusal);
        }

        SicknessSettings? row = await dbContext.SicknessSettings
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            row = new SicknessSettings
            {
                Id = Guid.NewGuid(),
                TenantId = currentTenant.TenantId ?? Guid.Empty,
            };

            dbContext.SicknessSettings.Add(row);
        }

        row.Bradford = new BradfordSettings
        {
            WindowWeeks = settings.Bradford.WindowWeeks,
            MergeAcrossNonWorkingDays = settings.Bradford.MergeAcrossNonWorkingDays,
            HalfDaysAsHalf = settings.Bradford.HalfDaysAsHalf,
            HonourExclusions = settings.Bradford.HonourExclusions,

            // Sorted on the way in, so Band can read them in any order and the screen
            // draws them from lowest to highest without sorting them itself.
            Thresholds = [.. settings.Bradford.Thresholds.OrderBy(threshold => threshold.Min)],
        };

        row.LongTermDays = settings.LongTermDays;
        row.OhTriggerDays = settings.OhTriggerDays;
        row.RetentionMonths = settings.RetentionMonths;
        row.UpdatedByUserId = Guid.TryParse(requestContext.UserId, out Guid userId)
            ? userId
            : null;
        row.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return SicknessSettingsResult.Ok(Describe(row));
    }

    public async Task<SicknessPurgeTally> RetentionPreviewAsync(
        CancellationToken cancellationToken = default) =>
        await TallyAsync(take: false, cancellationToken);

    public async Task<SicknessPurgeTally> PurgeRetainedDetailAsync(
        CancellationToken cancellationToken = default) =>
        await TallyAsync(take: true, cancellationToken);

    // One method for both, so what the preview counts and what the purge takes cannot
    // drift. The difference between them is the single flag, which is also the whole
    // difference HR are being asked to confirm.
    private async Task<SicknessPurgeTally> TallyAsync(
        bool take,
        CancellationToken cancellationToken)
    {
        int months = (await StoredAsync(cancellationToken)).RetentionMonths;

        if (months < 1)
        {
            return SicknessPurgeTally.Nothing(months);
        }

        DateOnly today = await TodayAsync(cancellationToken);

        // Narrowed in SQL as far as the date goes, then judged in memory: whether there
        // is anything left to clear depends on a jsonb collection and three nullable
        // strings, and the cut-off itself is a month arithmetic the database would have
        // to be told twice.
        DateOnly cutoff = today.AddMonths(-months);

        List<SicknessRecord> candidates = await dbContext.SicknessRecords
            .Where(record => record.AbsenceState == AbsenceState.Returned
                && record.EndDate != null
                && record.EndDate <= cutoff)
            .ToListAsync(cancellationToken);

        List<SicknessRecord> eligible =
        [
            .. candidates.Where(record =>
                SicknessRetention.IsEligible(
                    record.AbsenceState, record.EndDate, today, months)
                && SicknessRetention.HasDetailToClear(
                    record.ReasonDetail,
                    record.RtwNotes,
                    record.ExclusionReason,
                    record.Documents.Count)),
        ];

        if (eligible.Count == 0)
        {
            dbContext.ChangeTracker.Clear();
            return SicknessPurgeTally.Nothing(months);
        }

        SicknessPurgeTally tally = new()
        {
            Records = eligible.Count,
            Documents = eligible.Sum(record => record.Documents.Count),
            Oldest = eligible.Min(record => record.EndDate),
            Newest = eligible.Max(record => record.EndDate),
            RetentionMonths = months,
        };

        if (!take)
        {
            // Read for counting only. Left tracked, a later save in the same scope would
            // write them back unchanged and bank an audit entry for a preview.
            dbContext.ChangeTracker.Clear();
            return tally;
        }

        List<Guid> files =
        [
            .. eligible
                .SelectMany(record => record.Documents)
                .Select(document => document.FileId)
                .OfType<Guid>(),
        ];

        foreach (SicknessRecord record in eligible)
        {
            record.ReasonDetail = null;
            record.RtwNotes = null;

            // The written case goes; the category stays. ExclusionCategory is why a
            // disability-related absence is outside the Bradford score, and removing it
            // would put that absence back into a figure the company has published.
            record.ExclusionReason = null;

            // Replaced, not cleared in place: the column is jsonb behind a value
            // comparer and a mutated collection is not seen as a change.
            record.Documents = [];
            record.UpdatedAt = timeProvider.GetUtcNow();
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // After the rows are saved, never before. A file deleted first and a save that
        // then failed would leave a record pointing at nothing; this way the worst case
        // is an orphaned file, which is recoverable and private.
        foreach (Guid fileId in files)
        {
            await fileStorage.DeleteAsync(
                fileId, Domain.Authorization.Viewer.Everything, cancellationToken);
        }

        return tally;
    }

    // The company's own date. A retention period measured in months should turn over
    // where the company is, not at midnight UTC.
    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return TenantClock.DayOf(timeProvider.GetUtcNow(), null);
        }

        TenantSettings? tenantSettings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), tenantSettings?.TimeZoneId);
    }

    private async Task<SicknessSettings> StoredAsync(CancellationToken cancellationToken) =>
        await dbContext.SicknessSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken)
        ?? new SicknessSettings { TenantId = currentTenant.TenantId ?? Guid.Empty };

    private static SicknessSettingsDto Describe(SicknessSettings row) => new()
    {
        Bradford = new BradfordSettingsDto
        {
            WindowWeeks = row.Bradford.WindowWeeks,
            MergeAcrossNonWorkingDays = row.Bradford.MergeAcrossNonWorkingDays,
            HalfDaysAsHalf = row.Bradford.HalfDaysAsHalf,
            HonourExclusions = row.Bradford.HonourExclusions,
            Thresholds = row.Bradford.Thresholds,
        },
        LongTermDays = row.LongTermDays,
        OhTriggerDays = row.OhTriggerDays,
        RetentionMonths = row.RetentionMonths,
    };
}

// What the modules that score absence read, so none of them has to know where the
// settings live or what to do when a company has not saved any.
//
// Four places used BradfordSettings.Default outright — two reads in the sickness
// register, the attrition board, and the long-term count — and a company that set a
// 26-week window got a 52-week score from all four.
//
// Named for absence rather than sickness because SicknessRules is already a record in
// SicknessRuleResolver, which is about the scheme governing one person's pay.
internal sealed class AbsenceRules(MoteeDbContext dbContext, ICurrentTenant currentTenant)
{
    private SicknessSettings? _cached;

    public async Task<SicknessSettings> ForAsync(CancellationToken cancellationToken) =>
        _cached ??= await dbContext.SicknessSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken)
            ?? new SicknessSettings { TenantId = currentTenant.TenantId ?? Guid.Empty };

    public async Task<BradfordSettings> BradfordAsync(CancellationToken cancellationToken) =>
        (await ForAsync(cancellationToken)).Bradford;
}
