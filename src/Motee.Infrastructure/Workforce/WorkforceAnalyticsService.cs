using Microsoft.EntityFrameworkCore;
using Motee.Application.Tenancy;
using Motee.Application.Workforce;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Headcount;
using Motee.Domain.Offboarding;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Domain.Workforce;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Workforce;

// Turnover and hiring, worked out from the records that already hold them.
//
// Nothing is stored. The screen these feed held three hardcoded arrays, and
// the point of replacing them is that these figures move when the underlying
// records do — a resignation logged this morning is in this afternoon's
// turnover rate without anything having to recompute.
internal sealed class WorkforceAnalyticsService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    Authorization.EmployeeReach reach,
    TimeProvider timeProvider) : IWorkforceAnalyticsService
{
    // Two months. The point at which a vacancy has stopped being a search and
    // become a problem.
    private const int StaleAfterDays = 61;

    private List<Person>? _people;

    private Dictionary<Guid, string>? _departments;

    // What the two caches above were loaded for. They are per-request and a request has
    // one caller, so in the product this never changes — but a caller is now part of what
    // the answer depends on, and a cache that ignores half its key is the kind of thing
    // that holds until the day somebody reuses the instance.
    private Viewer? _loadedFor;

    private string? _zone;

    public async Task<WorkforceOverviewDto> OverviewAsync(
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        List<Person> people = await PeopleAsync(viewer, cancellationToken);

        List<Person> inPost =
            [.. people.Where(person => EmployeeLifecycle.InPost.Contains(person.Status) && person.Spell.Start is not null)];

        DateOnly yearAgo = today.AddYears(-1);

        List<Exit> exits = await ExitsBetweenAsync(
            yearAgo, today, null, viewer, cancellationToken);

        int opening = Headcounts.OnDay([.. people.Select(person => person.Spell)], yearAgo);

        TurnoverTally tally = Turnover.Of(
            exits, Turnover.AverageHeadcount(opening, inPost.Count));

        return new WorkforceOverviewDto
        {
            AsOf = today,
            Headcount = inPost.Count,
            AverageTenureYears = inPost.Count == 0
                ? 0m
                : Math.Round(
                    inPost.Sum(person =>
                        (today.DayNumber - person.Spell.Start!.Value.DayNumber) / 365.25m)
                        / inPost.Count,
                    1,
                    MidpointRounding.AwayFromZero),
            OpenVacancies = await OpenVacanciesAsync(null, viewer, cancellationToken),
            TurnoverRatePercent = tally.RatePercent,
            LeaversLastTwelveMonths = tally.Total,
        };
    }

    public async Task<IReadOnlyList<TurnoverRowDto>> TurnoverAsync(
        TurnoverQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        int year = query.Year ?? today.Year;

        List<Person> people = await PeopleAsync(viewer, cancellationToken);

        IReadOnlyDictionary<Guid, string> departments =
            await DepartmentsAsync(viewer, cancellationToken);

        List<TurnoverRowDto> rows = [];

        foreach (string period in PlanPeriods.QuartersOf(year))
        {
            if (PlanPeriods.Window(period) is not (DateOnly from, DateOnly to))
            {
                continue;
            }

            // A quarter still running is measured to today rather than to its
            // own end, or its rate reads as a fraction of a quarter nobody has
            // lived through yet.
            DateOnly closes = to < today ? to : today;

            if (from > today)
            {
                continue;
            }

            foreach ((Guid? departmentId, string? name) in Scope(departments, query.DepartmentId))
            {
                IReadOnlyCollection<Spell> spells =
                [
                    .. people
                        .Where(person => departmentId is null || person.DepartmentId == departmentId)
                        .Select(person => person.Spell),
                ];

                int average = Turnover.AverageHeadcount(
                    Headcounts.OnDay(spells, from), Headcounts.OnDay(spells, closes));

                TurnoverTally tally = Turnover.Of(
                    await ExitsBetweenAsync(
                        from, closes, departmentId, viewer, cancellationToken),
                    average);

                rows.Add(new TurnoverRowDto
                {
                    Period = period,
                    DepartmentId = departmentId,
                    DepartmentName = name,
                    AverageHeadcount = average,
                    Leavers = tally.Total,
                    Voluntary = tally.Voluntary,
                    Involuntary = tally.Involuntary,
                    Unclassified = tally.Unclassified,
                    RatePercent = tally.RatePercent,
                });
            }
        }

        return rows;
    }

    // The company row first, then each department. A null id is the company,
    // so a reader can tell the total from a department that happens to have
    // no name.
    private static IEnumerable<(Guid? Id, string? Name)> Scope(
        IReadOnlyDictionary<Guid, string> departments,
        Guid? only)
    {
        if (only is Guid wanted)
        {
            // Nothing at all for a department out of reach, rather than a row of zeroes
            // with no name on it. The figures would be empty either way — they are counted
            // over people this caller reaches — but a row answers "does that department
            // exist", and no row is the honest reply to a question that was not theirs.
            if (departments.TryGetValue(wanted, out string? named))
            {
                yield return (wanted, named);
            }

            yield break;
        }

        yield return (null, null);

        foreach ((Guid id, string name) in departments
            .OrderBy(entry => entry.Value, StringComparer.OrdinalIgnoreCase))
        {
            yield return (id, name);
        }
    }

    public async Task<IReadOnlyList<HiringRowDto>> HiringAsync(
        HiringQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        DateOnly since = today.AddMonths(-Math.Max(1, query.Months));
        DateOnly quarterStart = PlanPeriods.Window(PlanPeriods.QuarterOf(today))!.Value.Start;

        IReadOnlyDictionary<Guid, string> departments =
            await DepartmentsAsync(viewer, cancellationToken);

        IQueryable<Domain.Recruitment.Vacancy> posted = dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancy.DepartmentId != null);

        // Narrowed by department rather than by employee: a vacancy is a post with nobody
        // in it, so there is no employee to reach it through. See
        // EmployeeReach.DepartmentIdsOf.
        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.DepartmentIdsOf(viewer);

            posted = posted.Where(vacancy =>
                reachable.Contains(vacancy.DepartmentId!.Value));
        }

        List<Vacancy> vacancies = await posted
            .Select(vacancy => new Vacancy(
                vacancy.Id,
                vacancy.DepartmentId!.Value,
                vacancy.Status,
                vacancy.Openings,
                vacancy.PublishedAt,
                vacancy.ClosedAt))
            .ToListAsync(cancellationToken);

        List<Guid> ids = [.. vacancies.Select(vacancy => vacancy.Id)];

        // Offers, with the acceptance that filled the role. Read once for
        // every vacancy rather than per department.
        List<Offer> offers = ids.Count == 0
            ? []
            : await dbContext.CandidateOffers
                .AsNoTracking()
                .Join(
                    dbContext.Candidates.AsNoTracking().Where(c => ids.Contains(c.VacancyId)),
                    offer => offer.CandidateId,
                    candidate => candidate.Id,
                    (offer, candidate) => new Offer(
                        candidate.VacancyId, offer.Status, offer.SentAt, offer.RespondedAt))
                .ToListAsync(cancellationToken);

        List<HiringRowDto> rows = [];

        foreach ((Guid departmentId, string name) in departments
            .Where(entry => query.DepartmentId is null || entry.Key == query.DepartmentId)
            .OrderBy(entry => entry.Value, StringComparer.OrdinalIgnoreCase))
        {
            List<Vacancy> theirs =
                [.. vacancies.Where(vacancy => vacancy.DepartmentId == departmentId)];

            HashSet<Guid> theirIds = [.. theirs.Select(vacancy => vacancy.Id)];

            List<Offer> theirOffers =
                [.. offers.Where(offer => theirIds.Contains(offer.VacancyId))];

            List<Vacancy> recruiting =
                [.. theirs.Where(vacancy => Vacancies.IsRecruiting(vacancy.Status))];

            // Opened to accepted, for the roles that actually got filled
            // inside the window.
            List<Filled> filled =
            [
                .. theirOffers
                    .Where(offer => offer.Status == OfferStatus.Accepted
                        && offer.RespondedAt is not null)
                    .Select(offer => new
                    {
                        Opened = OpenedOn(theirs, offer.VacancyId, offer.SentAt),
                        Accepted = DateOnly.FromDateTime(offer.RespondedAt!.Value.UtcDateTime),
                    })
                    .Where(role => role.Accepted >= since)
                    .Select(role => new Filled(role.Opened, role.Accepted)),
            ];

            List<int> openFor =
            [
                .. recruiting
                    .Where(vacancy => vacancy.PublishedAt is not null)
                    .Select(vacancy => Hiring.DaysOpen(
                        DateOnly.FromDateTime(vacancy.PublishedAt!.Value.UtcDateTime), today)),
            ];

            int extended = theirOffers.Count(offer => offer.SentAt >= Instant(since));
            int accepted = theirOffers.Count(offer =>
                offer.Status == OfferStatus.Accepted && offer.SentAt >= Instant(since));

            rows.Add(new HiringRowDto
            {
                DepartmentId = departmentId,
                DepartmentName = name,
                OpenVacancies = recruiting.Count,

                // Openings still to fill, not vacancies: one vacancy
                // for three engineers is three openings.
                OpenHeadcount = recruiting.Sum(vacancy => Math.Max(1, vacancy.Openings)),
                AverageDaysToFill = Hiring.AverageDaysToFill(filled),
                OffersExtended = extended,
                OffersAccepted = accepted,
                AcceptanceRatePercent = Hiring.AcceptanceRate(extended, accepted),
                FilledThisQuarter = filled.Count(role => role.AcceptedOn >= quarterStart),
                StaleVacancies = openFor.Count(days => Hiring.IsStale(days, StaleAfterDays)),
                LongestOpenDays = openFor.Count == 0 ? 0 : openFor.Max(),
            });
        }

        return rows;
    }

    // When the role opened. The publication date where there is one, falling
    // back to the day the offer went out — a vacancy filled without ever
    // being published took no measurable time to fill, which is truer than
    // dating it from a null.
    private static DateOnly OpenedOn(
        IReadOnlyList<Vacancy> vacancies,
        Guid vacancyId,
        DateTimeOffset offerSentAt)
    {
        Vacancy? vacancy = vacancies.FirstOrDefault(row => row.Id == vacancyId);

        return vacancy?.PublishedAt is DateTimeOffset published
            ? DateOnly.FromDateTime(published.UtcDateTime)
            : DateOnly.FromDateTime(offerSentAt.UtcDateTime);
    }

    // Exits in a window, by last working date where offboarding recorded one
    // and by the employee's leaving date otherwise. Offboarding holds the
    // reason, which is the only thing that can split the figure.
    private async Task<List<Exit>> ExitsBetweenAsync(
        DateOnly from,
        DateOnly to,
        Guid? departmentId,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        List<Person> people = await PeopleAsync(viewer, cancellationToken);

        List<Person> left =
        [
            .. people.Where(person =>
                person.Spell.End is DateOnly end
                && end >= from
                && end <= to
                && (departmentId is null || person.DepartmentId == departmentId)),
        ];

        if (left.Count == 0)
        {
            return [];
        }

        List<Guid> ids = [.. left.Select(person => person.Id)];

        Dictionary<Guid, ExitReason> reasons = await dbContext.OffboardingRecords
            .AsNoTracking()
            .Where(record => ids.Contains(record.EmployeeId))
            .GroupBy(record => record.EmployeeId)
            .Select(group => group.OrderByDescending(record => record.InitiatedAt).First())
            .ToDictionaryAsync(
                record => record.EmployeeId, record => record.ExitReason, cancellationToken);

        return
        [
            .. left.Select(person => new Exit(
                reasons.TryGetValue(person.Id, out ExitReason reason) ? reason : null)),
        ];
    }

    private async Task<int> OpenVacanciesAsync(
        Guid? departmentId,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        IQueryable<Domain.Recruitment.Vacancy> posted = dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy =>
                (vacancy.Status == VacancyStatus.Open
                    || vacancy.Status == VacancyStatus.Interviewing
                    || vacancy.Status == VacancyStatus.OfferStage)
                && (departmentId == null || vacancy.DepartmentId == departmentId));

        // As in HiringAsync: by department, because a vacancy has nobody in it yet. A
        // vacancy with no department at all is counted only for a caller who reaches
        // everyone — there is nothing to narrow it by, and guessing would either hide a
        // real opening or show one that is not theirs.
        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.DepartmentIdsOf(viewer);

            posted = posted.Where(vacancy => vacancy.DepartmentId != null
                && reachable.Contains(vacancy.DepartmentId.Value));
        }

        List<Vacancy> recruiting = await posted
            .Select(vacancy => new Vacancy(
                vacancy.Id,
                vacancy.DepartmentId ?? Guid.Empty,
                vacancy.Status,
                vacancy.Openings,
                vacancy.PublishedAt,
                vacancy.ClosedAt))
            .ToListAsync(cancellationToken);

        return recruiting.Sum(vacancy => Math.Max(1, vacancy.Openings));
    }

    private static DateTimeOffset Instant(DateOnly day) =>
        new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private async Task<List<Person>> PeopleAsync(
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        Forget(viewer);

        if (_people is not null)
        {
            return _people;
        }

        IQueryable<Employee> people = dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Status != EmployeeStatus.Deleted);

        // Leavers included, which is the point of the figures — so this reaches through
        // whatever the scope names rather than only people in post.
        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.IdsOf(viewer);
            people = people.Where(employee => reachable.Contains(employee.Id));
        }

        _people = await people
            .Select(employee => new Person(
                employee.Id,
                employee.Status,
                employee.DepartmentId,
                new Spell(employee.StartDate, employee.DateOfLeaving)))
            .ToListAsync(cancellationToken);

        return _people;
    }

    private async Task<IReadOnlyDictionary<Guid, string>> DepartmentsAsync(
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        Forget(viewer);

        if (_departments is not null)
        {
            return _departments;
        }

        IQueryable<Domain.Organisation.Department> departments =
            dbContext.Departments.AsNoTracking();

        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.DepartmentIdsOf(viewer);

            departments = departments.Where(
                department => reachable.Contains(department.Id));
        }

        _departments = await departments
            .ToDictionaryAsync(
                department => department.Id, department => department.Name, cancellationToken);

        return _departments;
    }

    // Drops both caches when the caller changes. Within one request it never does.
    private void Forget(Viewer viewer)
    {
        if (_loadedFor == viewer)
        {
            return;
        }

        _people = null;
        _departments = null;
        _loadedFor = viewer;
    }

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken) =>
        TenantClock.DayOf(timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

    private async Task<string?> ZoneAsync(CancellationToken cancellationToken)
    {
        if (_zone is not null)
        {
            return _zone;
        }

        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        _zone = settings?.TimeZoneId;

        return _zone;
    }

    private sealed record Person(
        Guid Id,
        EmployeeStatus Status,
        Guid? DepartmentId,
        Spell Spell);

    private sealed record Vacancy(
        Guid Id,
        Guid DepartmentId,
        VacancyStatus Status,
        int Openings,
        DateTimeOffset? PublishedAt,
        DateTimeOffset? ClosedAt);

    private sealed record Offer(
        Guid VacancyId,
        OfferStatus Status,
        DateTimeOffset SentAt,
        DateTimeOffset? RespondedAt);
}
