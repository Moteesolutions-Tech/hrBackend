using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Onboarding;
using Motee.Application.Tenancy;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Api.Jobs;

// The day turning, for every company.
//
// Two things followed from a date and were done by nobody. Onboarding records were all
// created at PreBoarding and moved only by hand, so a company that does not babysit its
// pipeline had people three months in still filed under "signed, not started". And
// nothing anywhere moved a new hire past Onboarded — somebody at their desk for a
// fortnight read as not employed, and every figure that counts people left them out.
//
// Per tenant and in the tenant's own time zone, because the whole job is about which day
// it is. Run in UTC, a company in Lagos would see their joiners start an hour late and a
// company in the west an hour early, on the day it matters most to them.
public sealed class OnboardingDayJob(
    MoteeDbContext dbContext,
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<OnboardingDayJob> logger)
{
    public const string RecurringId = "onboarding-day";

    private sealed record Company(Guid Id, string? TimeZoneId);

    // Retried a couple of times and then left. There is no deadline: the job runs again
    // tomorrow and the dates will still say the same thing, so a bad night costs a day.
    [AutomaticRetry(Attempts = 2)]
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        // Every tenant, because this runs on a worker that belongs to none.
        //
        // Settings comes back whole and the zone is read here: it is a JSON column behind
        // a converter, so reaching into it in the query translates to nothing.
        List<Company> companies =
        [
            .. (await dbContext.Tenants
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .Select(tenant => new { tenant.Id, tenant.Settings })
                    .ToListAsync(cancellationToken))
                .Select(tenant => new Company(tenant.Id, tenant.Settings.TimeZoneId)),
        ];

        int moved = 0;
        int started = 0;

        foreach (Company company in companies)
        {
            // A scope each, so one company's work is saved and its tracked entities let
            // go before the next begins. Sharing one context across a hundred tenants
            // would hold every joiner of the day in memory and make one bad save the
            // end of the run.
            using IServiceScope scope = scopes.CreateScope();

            using (AmbientTenant.Use(company.Id))
            {
                try
                {
                    OnboardingDayResult result = await scope.ServiceProvider
                        .GetRequiredService<IOnboardingDay>()
                        .AdvanceAsync(
                            TenantClock.DayOf(timeProvider.GetUtcNow(), company.TimeZoneId),
                            cancellationToken);

                    moved += result.StagesMoved;
                    started += result.Started;
                }
                catch (Exception exception)
                {
                    // One company's bad data must not stop the other hundred's day from
                    // turning. Logged and carried on.
                    logger.LogError(
                        exception,
                        "The onboarding day could not be advanced for tenant {TenantId}.",
                        company.Id);
                }
            }
        }

        logger.LogInformation(
            "Onboarding day moved {Moved} stages and started {Started} people across "
                + "{Tenants} tenants.",
            moved,
            started,
            companies.Count);
    }
}
