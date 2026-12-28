using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Sickness;
using Motee.Application.Tenancy;
using Motee.Domain.Sickness;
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
