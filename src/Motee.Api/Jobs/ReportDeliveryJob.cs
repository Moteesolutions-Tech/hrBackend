using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Reports;
using Motee.Application.Tenancy;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Api.Jobs;

// Scheduled reports going out, for every company.
//
// Per tenant and in the tenant's own day, for the same reason as the onboarding sweep: a
// monthly report due on the first has to go out on the first where the company is. Run in
// UTC, a Lagos company's monthly report would leave on the last day of the previous month.
//
// The job does not build the files. It queues one export per recipient, under that
// recipient's own permissions, and the export worker builds and sends them — so a company
// with forty scheduled reports does not spend its midnight hour inside this loop.
public sealed class ReportDeliveryJob(
    MoteeDbContext dbContext,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<ReportDeliveryJob> logger)
{
    public const string RecurringId = "report-delivery";

    private sealed record Company(Guid Id, string? TimeZoneId);

    // Retried twice and then left. A delivery that fails tonight is still due tomorrow —
    // NextRunOn only moves once the recipients have been queued, and IsDue reads "today or
    // behind us", so nothing is silently skipped by a bad night.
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

        int delivered = 0;
        int queued = 0;
        int skipped = 0;

        foreach (Company company in companies)
        {
            // A scope each, so one company's deliveries are saved and let go before the
            // next begins.
            using IServiceScope scope = scopes.CreateScope();

            using (AmbientTenant.Use(company.Id))
            {
                try
                {
                    ReportDeliveryRunResult result = await scope.ServiceProvider
                        .GetRequiredService<IReportDeliveryRunner>()
                        .SendDueAsync(
                            TenantClock.DayOf(timeProvider.GetUtcNow(), company.TimeZoneId),
                            cancellationToken);

                    delivered += result.Delivered;
                    queued += result.Queued;
                    skipped += result.Skipped;
                }
                catch (Exception exception)
                {
                    // One company's bad schedule must not stop the other hundred's reports
                    // from going out.
                    logger.LogError(
                        exception,
                        "Scheduled reports could not be sent for tenant {TenantId}.",
                        company.Id);
                }
            }
        }

        logger.LogInformation(
            "Report delivery sent {Delivered} schedules as {Queued} exports and skipped "
                + "{Skipped} across {Tenants} tenants.",
            delivered,
            queued,
            skipped,
            companies.Count);
    }
}
