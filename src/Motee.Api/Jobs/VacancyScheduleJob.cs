using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Api.Jobs;

// Vacancies going live, and closing, on their own dates.
//
// Per tenant and in the tenant's own day, like the other date-driven sweeps: a role
// scheduled for Monday has to go out on Monday where the company is. Run in UTC, a Lagos
// company's Monday vacancy would appear on Sunday evening.
public sealed class VacancyScheduleJob(
    MoteeDbContext dbContext,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<VacancyScheduleJob> logger)
{
    public const string RecurringId = "vacancy-schedule";

    private sealed record Company(Guid Id, string? TimeZoneId);

    // Retried twice and then left. There is no deadline: a vacancy due today is still due
    // tomorrow, because the sweep reads "due on or before today" rather than "due exactly
    // today", so a bad night costs a day rather than a publication.
    [AutomaticRetry(Attempts = 2)]
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        List<Company> companies =
        [
            .. (await dbContext.Tenants
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .Select(tenant => new { tenant.Id, tenant.Settings })
                    .ToListAsync(cancellationToken))
                .Select(tenant => new Company(tenant.Id, tenant.Settings.TimeZoneId)),
        ];

        int published = 0;
        int closed = 0;
        int refused = 0;

        foreach (Company company in companies)
        {
            using IServiceScope scope = scopes.CreateScope();

            using (AmbientTenant.Use(company.Id))
            {
                try
                {
                    VacancyScheduleRunResult result = await scope.ServiceProvider
                        .GetRequiredService<IVacancyScheduleRunner>()
                        .RunDueAsync(
                            TenantClock.DayOf(timeProvider.GetUtcNow(), company.TimeZoneId),
                            cancellationToken);

                    published += result.Published;
                    closed += result.Closed;
                    refused += result.Refused;
                }
                catch (Exception exception)
                {
                    // One company's bad vacancy must not stop the other hundred's roles
                    // from going live.
                    logger.LogError(
                        exception,
                        "Scheduled vacancies could not be run for tenant {TenantId}.",
                        company.Id);
                }
            }
        }

        logger.LogInformation(
            "Vacancy schedule published {Published}, closed {Closed} and refused "
                + "{Refused} across {Tenants} tenants.",
            published,
            closed,
            refused,
            companies.Count);
    }
}
