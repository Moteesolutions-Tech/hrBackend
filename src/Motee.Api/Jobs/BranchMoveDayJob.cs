using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Organisation;
using Motee.Application.Tenancy;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Api.Jobs;

// Approved branch moves whose day has come.
//
// A transfer is decided once and takes effect later — often months later — so approving
// one cannot be what moves the person. Nothing else would: the chain settles, the row
// says Approved, and the employee record would sit at the old branch for ever.
//
// Per tenant and in the tenant's own time zone, like the onboarding day, because the
// whole job is about which day it is. Run in UTC, a company in Lagos would see transfers
// land an hour late and a company in the west an hour early, on the day it matters most.
//
// Hourly rather than daily for the same reason. Each pass is one narrow partial-index
// query per tenant, so the cost is in the loop rather than the work, and most passes
// find nothing.
public sealed class BranchMoveDayJob(
    MoteeDbContext dbContext,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<BranchMoveDayJob> logger)
{
    public const string RecurringId = "branch-move-day";

    private sealed record Company(Guid Id, string? TimeZoneId);

    // Retried a couple of times and then left. There is no deadline: the job runs again
    // next hour and the dates will still say the same thing, so a bad pass costs an hour.
    [AutomaticRetry(Attempts = 2)]
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        // Every tenant, because this runs on a worker that belongs to none. Settings comes
        // back whole and the zone is read here: it is a JSON column behind a converter, so
        // reaching into it in the query translates to nothing.
        List<Company> companies =
        [
            .. (await dbContext.Tenants
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .Select(tenant => new { tenant.Id, tenant.Settings })
                    .ToListAsync(cancellationToken))
                .Select(tenant => new Company(tenant.Id, tenant.Settings.TimeZoneId)),
        ];

        int applied = 0;

        foreach (Company company in companies)
        {
            // A scope each, so one company's work is saved and its tracked entities let go
            // before the next begins.
            using IServiceScope scope = scopes.CreateScope();

            using (AmbientTenant.Use(company.Id))
            {
                try
                {
                    applied += await scope.ServiceProvider
                        .GetRequiredService<IBranchMoveService>()
                        .ApplyDueAsync(
                            TenantClock.DayOf(timeProvider.GetUtcNow(), company.TimeZoneId),
                            cancellationToken);
                }
                catch (Exception exception)
                {
                    // One company's bad data must not stop the other hundred's transfers
                    // from landing. Logged and carried on.
                    logger.LogError(
                        exception,
                        "Branch moves could not be applied for tenant {TenantId}.",
                        company.Id);
                }
            }
        }

        if (applied > 0)
        {
            logger.LogInformation(
                "Applied {Applied} branch moves across {Tenants} tenants.",
                applied,
                companies.Count);
        }
    }
}
