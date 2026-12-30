using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Branches;
using Motee.Application.Tenancy;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Api.Jobs;

// Scheduled branch reports going out, for every company.
//
// The same shape as the saved-report deliveries beside it, and for the same reason: a
// weekly report due on Monday has to go out on Monday where the company is. Run in UTC, a
// Lagos company's Monday report would leave on Sunday evening.
//
// The job does not build the files. It queues one export per recipient, under that
// recipient's own reach, and the export worker builds and sends them.
public sealed class BranchReportJob(
    MoteeDbContext dbContext,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<BranchReportJob> logger)
{
    public const string RecurringId = "branch-reports";

    private sealed record Company(Guid Id, string? TimeZoneId);

    // Retried twice and then left. A send that fails tonight is still due tomorrow:
    // NextRunOn only moves once the recipients have been queued, and IsDue reads "today
    // or behind us", so nothing is silently skipped by a bad night.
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

        int sent = 0;
        int queued = 0;
        int skipped = 0;

        foreach (Company company in companies)
        {
            using IServiceScope scope = scopes.CreateScope();

            using (AmbientTenant.Use(company.Id))
            {
                try
                {
                    BranchReportRunResult result = await scope.ServiceProvider
                        .GetRequiredService<IBranchReportRunner>()
                        .SendDueAsync(
                            TenantClock.DayOf(timeProvider.GetUtcNow(), company.TimeZoneId),
                            cancellationToken);

                    sent += result.Sent;
                    queued += result.Queued;
                    skipped += result.Skipped;
                }
                catch (Exception exception)
                {
                    // One company's bad schedule must not stop the other hundred's
                    // reports from going out.
                    logger.LogError(
                        exception,
                        "Branch reports could not be sent for tenant {TenantId}.",
                        company.Id);
                }
            }
        }

        logger.LogInformation(
            "Branch reports sent {Sent} schedules as {Queued} exports and skipped "
                + "{Skipped} recipients across {Tenants} tenants.",
            sent,
            queued,
            skipped,
            companies.Count);
    }
}
