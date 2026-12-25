using Microsoft.EntityFrameworkCore;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

internal sealed class RecruitmentSettingsService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider) : IRecruitmentSettingsService
{
    public async Task<RecruitmentSettingsDto> GetAsync(
        CancellationToken cancellationToken = default)
    {
        RecruitmentSettings? settings = await dbContext.RecruitmentSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        // The defaults rather than a 404. A company that has never opened the
        // screen has settings — they are the ones they were given — and making
        // every caller handle "no row yet" is how a null reaches the accept
        // path and decides nothing automatic should happen for a reason nobody
        // intended.
        return new RecruitmentSettingsDto
        {
            AutoOnboardOnAccept = settings?.AutoOnboardOnAccept ?? false,
        };
    }

    public async Task<RecruitmentSettingsDto> SaveAsync(
        RecruitmentSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        RecruitmentSettings? settings = await dbContext.RecruitmentSettings
            .FirstOrDefaultAsync(cancellationToken);

        DateTimeOffset now = timeProvider.GetUtcNow();

        if (settings is null)
        {
            settings = new RecruitmentSettings
            {
                Id = Guid.NewGuid(),

                // Set explicitly rather than left to the tenant filter, which
                // populates on save but not in time for the unique index to be
                // reasoned about here.
                TenantId = currentTenant.TenantId ?? Guid.Empty,
                CreatedAt = now,
            };

            dbContext.RecruitmentSettings.Add(settings);
        }

        settings.AutoOnboardOnAccept = request.AutoOnboardOnAccept;
        settings.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return new RecruitmentSettingsDto
        {
            AutoOnboardOnAccept = settings.AutoOnboardOnAccept,
        };
    }
}
