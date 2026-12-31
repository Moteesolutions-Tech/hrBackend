using Hangfire;
using Motee.Application.Alerts;

namespace Motee.Api.Jobs;

// Registers the recurring jobs, after the application is already serving.
//
// This used to run inline during startup, which meant the first thing the process
// did was open a database connection — and a refused one took the whole API down
// before it bound a port. That is the wrong failure in both places it happens: on a
// developer's machine the API will not boot because a tunnel is closed, and in
// production a database that is thirty seconds behind the app turns a rolling
// deploy into an outage.
//
// Nothing about registering a cron entry needs to happen before the first request.
// Health checks answer, sign-in works, and the only thing missing in the window is
// a job that runs at a quarter past midnight.
//
// Retried rather than attempted once. A single try that fails quietly would leave a
// server where leave carry-over never runs and nothing says so — which is worse
// than crashing, because it is invisible until January.
internal sealed class RecurringJobRegistrar(
    IRecurringJobManager recurringJobs,
    IAlertSink alerts,
    ILogger<RecurringJobRegistrar> logger) : BackgroundService
{
    // Short at first, because the overwhelmingly common case is a database that is
    // seconds from ready. Capped so a long outage does not spin.
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan MaximumDelay = TimeSpan.FromMinutes(1);

    // Roughly a minute and a half of trying before anybody is told. Below that it is
    // a slow start rather than a problem, and alerting on every deploy is how an
    // alert stops being read.
    private const int AttemptsBeforeAlerting = 6;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan delay = FirstDelay;
        int attempt = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            attempt++;

            try
            {
                // Idempotent, which is what makes retrying safe: AddOrUpdate on an
                // id that already exists rewrites the schedule rather than adding a
                // second copy of the job.
                recurringJobs.AddOrUpdate<LeaveYearEndJob>(
                    LeaveYearEndJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),

                    // Just after midnight UTC. Late enough that a company whose year
                    // turned over at midnight has genuinely started the new one;
                    // early enough that carry-over is in place before anybody books
                    // leave against it on the first morning.
                    "15 0 * * *");

                // An hour later, and after carry-over, so a contract and the
                // leave year never land in somebody's panel at the same minute.
                // Early enough to be waiting when the first person signs in.
                recurringJobs.AddOrUpdate<ExpirySweepJob>(
                    ExpirySweepJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "0 6 * * *");

                // Hourly rather than daily, because "daily" is a different moment in
                // each company's time zone and this job is entirely about which day it
                // is there. An hourly sweep means every company's midnight is picked up
                // within the hour of it happening, wherever they are; a single nightly
                // run in UTC would have joiners west of it starting half a day late.
                // Each pass is a narrow query per tenant, so the cost is in the loop
                // rather than the work.
                recurringJobs.AddOrUpdate<OnboardingDayJob>(
                    OnboardingDayJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "20 * * * *");

                // Hourly and in each company's own day, for the same reason as the
                // onboarding sweep: a transfer dated today has to land today wherever the
                // company is. Half past, so the two hourly passes do not open a context
                // per tenant at the same minute.
                recurringJobs.AddOrUpdate<BranchMoveDayJob>(
                    BranchMoveDayJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "30 * * * *");

                // Hourly and in each company's own day again, because a report due on the
                // first has to leave on the first where the company is. Ten to the hour,
                // so it does not share a minute with the other two per-tenant sweeps.
                recurringJobs.AddOrUpdate<ReportDeliveryJob>(
                    ReportDeliveryJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "50 * * * *");

                // Hourly and per company, because a weekly branch report due on Monday has
                // to leave on Monday where the company is. Five past, keeping it off the
                // minute every other per-tenant sweep uses.
                //
                // The send-at time on a schedule is not honoured to the minute: this
                // reads whole days, so a report set for 07:00 goes out on the first pass
                // of its due day rather than at seven exactly. Deliberate for now — the
                // alternative is a per-tenant time comparison on every hourly pass — and
                // the day is the part a reader notices.
                recurringJobs.AddOrUpdate<BranchReportJob>(
                    BranchReportJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "5 * * * *");

                // Hourly and per company for the same reason: a role scheduled for Monday
                // has to go live on Monday where the company is. Quarter past, keeping
                // the per-tenant sweeps a quarter of an hour apart from each other.
                recurringJobs.AddOrUpdate<VacancyScheduleJob>(
                    VacancyScheduleJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "15 * * * *");

                // Every minute, unlike the others above, because it is not a daily
                // report: it asks people who are clocked in right now whether they
                // are still there. The shortest interval a company may configure is
                // a minute, and a slower sweep would quietly round that up. Most
                // runs find nothing — presence checking is off until switched on.
                recurringJobs.AddOrUpdate<PresenceCheckJob>(
                    PresenceCheckJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "* * * * *");

                // Small hours, and after the other daily work, because it deletes things
                // and a sweep that races a sweep is how a half-finished purge happens.
                // Daily rather than hourly: both its cut-offs are thirty days, so running
                // it twenty-four times a day would find the same nothing twenty-three
                // times. Nobody is waiting on it either — a file reaped tomorrow morning
                // rather than tonight costs a day of storage.
                recurringJobs.AddOrUpdate<TrashSweepJob>(
                    TrashSweepJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "40 3 * * *");

                // Companies whose closure date has passed, and requests nobody answered.
                //
                // Daily, and after the trash sweep rather than before: both delete, and
                // a company being purged while its own bin is being emptied is two jobs
                // deleting the same rows. Once a day is right for a date — a deletion
                // that happens at four in the morning on the day it was set for is on
                // time, and running it hourly would only find the same nothing.
                recurringJobs.AddOrUpdate<AccountClosureJob>(
                    AccountClosureJob.RecurringId,
                    job => job.RunAsync(CancellationToken.None),
                    "55 3 * * *");

                logger.LogInformation(
                    "Recurring jobs registered on attempt {Attempt}.", attempt);

                return;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    exception,
                    "Could not register recurring jobs (attempt {Attempt}). Retrying in {Delay}.",
                    attempt,
                    delay);

                if (attempt == AttemptsBeforeAlerting)
                {
                    await RaiseAsync(exception, attempt);
                }

                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                delay = delay < MaximumDelay
                    ? TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaximumDelay.Ticks))
                    : MaximumDelay;
            }
        }
    }

    // Raised once, at the point it stops looking like a slow start. Keeping quiet
    // for ever would hide a server whose scheduled work never runs; alerting every
    // attempt would bury the one message that matters.
    private async Task RaiseAsync(Exception exception, int attempt)
    {
        try
        {
            await alerts.RaiseAsync(new Alert
            {
                Severity = AlertSeverity.Critical,
                Title = "Recurring jobs could not be registered",
                Detail =
                    $"{exception.GetType().Name}: {exception.Message}. Still retrying. "
                    + "Until this succeeds, nothing scheduled runs — including leave "
                    + "carry-over at the turn of the year.",
                Fingerprint = $"startup|recurring-jobs|{exception.GetType().FullName}",
                Facts = new Dictionary<string, string?>
                {
                    ["Attempts"] = attempt.ToString(),
                },
            });
        }
        catch (Exception alerting)
        {
            // An alert sink that is itself broken must not stop the retry loop. The
            // log line above has already recorded the original failure.
            logger.LogError(alerting, "Could not raise the recurring-jobs alert.");
        }
    }
}
