using Microsoft.EntityFrameworkCore;
using Motee.Application.Onboarding;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Onboarding;

internal sealed class OnboardingDay(
    MoteeDbContext dbContext,
    Application.Tenancy.ICurrentTenant currentTenant,
    TimeProvider timeProvider) : IOnboardingDay
{
    // Not injected, like everywhere else that needs it: the calendar caches the
    // company's zone for its own lifetime, so it is built per service rather than
    // registered.
    private readonly TenantCalendar _calendar = new(dbContext, currentTenant, timeProvider);

    public async Task<OnboardingDayResult> AdvanceAsync(
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        int moved = await MoveStagesAsync(today, now, cancellationToken);
        int started = await StartPeopleAsync(today, now, cancellationToken);

        if (moved + started > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return new OnboardingDayResult { StagesMoved = moved, Started = started };
    }

    public async Task<EmployeeStatus?> StatusForAsync(
        EmployeeStatus status,
        DateOnly? startDate,
        EmploymentType? employmentType,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        // The free half first. Most writes are to people who started years ago or have
        // no date at all, and none of those should cost a lookup. A probation period can
        // only change which status they move to, never whether they move, so asking
        // without one is a safe way to find out whether to ask properly.
        if (EmployeeLifecycle.Started(status, startDate, today, probationMonths: 0) is null)
        {
            return null;
        }

        return EmployeeLifecycle.Started(
            status,
            startDate,
            today,
            await ProbationMonthsAsync(employmentType, cancellationToken));
    }

    private sealed record Dated(OnboardingRecord Record, DateOnly? StartDate);

    // The stage, from the employee's start date.
    //
    // Records somebody has moved by hand are left out in SQL rather than skipped here.
    // HR putting a late starter back to PreBoarding and finding them at ThirtyDay the
    // next morning is the system arguing with the person who knows why.
    private async Task<int> MoveStagesAsync(
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<Dated> open = await (
            from record in dbContext.OnboardingRecords
            where record.Stage != OnboardingStage.Completed
                && record.StageSetManuallyAt == null
            join employee in dbContext.Employees on record.EmployeeId equals employee.Id
            select new Dated(record, employee.StartDate))
            .ToListAsync(cancellationToken);

        int moved = 0;

        foreach (Dated row in open)
        {
            OnboardingStage stage = OnboardingLifecycle.StageOn(row.StartDate, today);

            if (stage == row.Record.Stage)
            {
                continue;
            }

            row.Record.Stage = stage;
            row.Record.UpdatedAt = now;
            moved++;
        }

        return moved;
    }

    // The employee's own status. Nothing in the system did this: invitation created them
    // Pending, accepting made them Onboarded, and there it stopped.
    private async Task<int> StartPeopleAsync(
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<Employee> starting = await dbContext.Employees
            .Where(employee =>
                (employee.Status == EmployeeStatus.Pending
                    || employee.Status == EmployeeStatus.Onboarded)
                && employee.StartDate != null
                && employee.StartDate <= today)
            .ToListAsync(cancellationToken);

        if (starting.Count == 0)
        {
            return 0;
        }

        // One lookup for the company rather than one per person: a hiring intake of
        // twenty people is twenty rows against the same handful of employment types.
        Dictionary<EmploymentType, int> probation = await dbContext.EmploymentTypeConfigs
            .AsNoTracking()
            .Where(config => config.Kind != null && config.ProbationMonths > 0)
            .ToDictionaryAsync(
                config => config.Kind!.Value,
                config => config.ProbationMonths,
                cancellationToken);

        int started = 0;

        foreach (Employee employee in starting)
        {
            EmployeeStatus? became = EmployeeLifecycle.Started(
                employee.Status,
                employee.StartDate,
                today,
                Months(probation, employee.EmploymentType));

            if (became is not EmployeeStatus status)
            {
                continue;
            }

            employee.Status = status;
            employee.UpdatedAt = now;
            started++;
        }

        return started;
    }

    private async Task<int> ProbationMonthsAsync(
        EmploymentType? employmentType,
        CancellationToken cancellationToken)
    {
        if (employmentType is not EmploymentType kind)
        {
            return 0;
        }

        return await dbContext.EmploymentTypeConfigs
            .AsNoTracking()
            .Where(config => config.Kind == kind)
            .Select(config => config.ProbationMonths)
            .FirstOrDefaultAsync(cancellationToken);
    }

    // Nothing configured is no probation. A company that has not set one up hires people
    // outright, which is both the honest reading and the safer one: Probation is the
    // status with consequences attached to it.
    private static int Months(
        Dictionary<EmploymentType, int> probation,
        EmploymentType? employmentType) =>
        employmentType is EmploymentType kind ? probation.GetValueOrDefault(kind) : 0;
}
