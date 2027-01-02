using Microsoft.EntityFrameworkCore;
using Motee.Application.Leave;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Leave;

// What an approver should see before deciding, and what the form should see before
// submitting: who else in the team is off, whether the nominated cover is away too, and
// whether saying yes would leave the department short.
//
// The browser worked these out from whatever requests it happened to have loaded, against
// a ratio hardcoded in the client and a headcount assembled from the employees on screen.
// So the answer changed with the page, a company could not move the line, and nobody
// outside the browser — a notification, an export, a mobile client — could see them at
// all.
//
// Answered in batches rather than one at a time, because the review screen opens its
// modal from the row it already has and never fetches the request again. A page of
// twenty-five asks three queries, the same three a page of two hundred asks.
internal sealed class LeaveWarnings(
    MoteeDbContext dbContext,
    Authorization.EmployeeReach reach,
    ICurrentTenant currentTenant)
{
    // A request to warn about: one that exists, or one somebody is still typing.
    //
    // RequestId is null for a prospective request, and on an amendment it is the request
    // being amended — which is exactly what must not count against itself. A pending
    // request occupies its own dates, so without this an edit that keeps the same range
    // reports its own author as a colleague who is already off.
    internal readonly record struct LeaveSubject(
        Guid? RequestId,
        Guid EmployeeId,
        Guid? ReliefEmployeeId,
        DateOnly StartDate,
        DateOnly EndDate);

    public async Task<IReadOnlyList<LeaveWarningDto>> ForAsync(
        LeaveSubject subject,
        Viewer viewer,
        CancellationToken cancellationToken = default) =>
        (await ForManyAsync([subject], viewer, cancellationToken))[0];

    // Answers in the order they were asked, rather than as a dictionary keyed by request
    // id: a prospective request has no id to key on, and the two callers would otherwise
    // need different methods for the same rule.
    public async Task<IReadOnlyList<IReadOnlyList<LeaveWarningDto>>> ForManyAsync(
        IReadOnlyList<LeaveSubject> subjects,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (subjects.Count == 0)
        {
            return [];
        }

        HashSet<Guid> people = [.. subjects.Select(subject => subject.EmployeeId)];

        foreach (LeaveSubject subject in subjects)
        {
            if (subject.ReliefEmployeeId is Guid relief)
            {
                people.Add(relief);
            }
        }

        List<Person> known = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => people.Contains(employee.Id))
            .Select(employee => new Person(
                employee.Id,
                employee.DepartmentId,
                employee.FirstName + " " + employee.LastName,
                dbContext.Departments
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name)
                    .FirstOrDefault()))
            .ToListAsync(cancellationToken);

        // Bounded by the dates asked about rather than by the company, so the window is
        // a page's worth of leave however many people the company has. Read whole and
        // matched in memory, because each subject overlaps a different slice of it and
        // one query per subject is the thing this class exists to avoid.
        DateOnly from = subjects.Min(subject => subject.StartDate);
        DateOnly to = subjects.Max(subject => subject.EndDate);

        List<Away> away = await dbContext.LeaveRequests
            .AsNoTracking()
            .Where(request => request.StartDate <= to
                && request.EndDate >= from
                && (request.Status == LeaveRequestStatus.Pending
                    || request.Status == LeaveRequestStatus.Approved))
            .Select(request => new Away(
                request.Id,
                request.EmployeeId,
                request.StartDate,
                request.EndDate,
                request.Status,
                dbContext.Employees
                    .Where(employee => employee.Id == request.EmployeeId)
                    .Select(employee => employee.DepartmentId)
                    .FirstOrDefault(),
                dbContext.Employees
                    .Where(employee => employee.Id == request.EmployeeId)
                    .Select(employee => employee.FirstName + " " + employee.LastName)
                    .FirstOrDefault() ?? "Unknown"))
            .ToListAsync(cancellationToken);

        // Whose names the caller is allowed to read. The count is never gated — the
        // coverage arithmetic has to be the truth about the department, or an employee
        // with a narrow scope is told their team is fine when it is not — but a name is a
        // different question. An employee booking their own leave learns that four
        // colleagues are off without learning which four.
        //
        // Asked only of the people who are actually away, so the set is a page's worth
        // rather than a company's, and only for a caller who cannot see everybody.
        HashSet<Guid> awayIds = [.. away.Select(other => other.EmployeeId)];

        HashSet<Guid>? named = viewer.ReachesEveryone
            ? null
            : [
                .. await reach.IdsOf(viewer)
                    .Where(id => awayIds.Contains(id))
                    .ToListAsync(cancellationToken),
            ];

        // Who the department actually has, not who the screen had loaded. Only the
        // departments the subjects belong to: counting every department in the company
        // to answer a page of one person's leave is the query that turns into a problem
        // at a few thousand staff.
        HashSet<Guid> departments =
        [
            .. known
                .Where(person => person.DepartmentId is not null)
                .Select(person => person.DepartmentId!.Value),
        ];

        List<Headcount> sizes = departments.Count == 0
            ? []
            : await dbContext.Employees
                .AsNoTracking()
                .Where(employee => employee.DepartmentId != null
                    && departments.Contains(employee.DepartmentId.Value)
                    && EmployeeLifecycle.InPost.Contains(employee.Status))
                .GroupBy(employee => employee.DepartmentId!.Value)
                .Select(department => new Headcount(department.Key, department.Count()))
                .ToListAsync(cancellationToken);

        Dictionary<Guid, int> headcount = sizes.ToDictionary(
            size => size.DepartmentId, size => size.Size);

        decimal ratio = await RatioAsync(cancellationToken);

        List<IReadOnlyList<LeaveWarningDto>> answers = new(subjects.Count);

        foreach (LeaveSubject subject in subjects)
        {
            answers.Add(For(subject, known, away, headcount, named, ratio));
        }

        return answers;
    }

    private static IReadOnlyList<LeaveWarningDto> For(
        LeaveSubject subject,
        List<Person> known,
        List<Away> away,
        Dictionary<Guid, int> headcount,
        HashSet<Guid>? named,
        decimal ratio)
    {
        List<LeaveWarningDto> warnings = [];

        // Cover first, because it is the one an approver can do something about: the
        // other two are told, this one can be reassigned.
        if (subject.ReliefEmployeeId is Guid reliefId)
        {
            Away? clash = away.FirstOrDefault(other => other.EmployeeId == reliefId
                && other.RequestId != subject.RequestId
                && Overlaps(other, subject));

            if (clash is not null)
            {
                string who = known
                    .FirstOrDefault(person => person.Id == reliefId)?.Name
                    ?? "The relief employee";

                // Named whatever the caller's scope, unlike the colleagues below: the
                // requester chose this person as their cover and the name is already on
                // the request in front of them. Withholding it would leave "somebody is
                // assigned as cover but is away", which is useless.
                warnings.Add(new LeaveWarningDto
                {
                    Kind = LeaveWarningKind.CoverAlsoAway,
                    Message = $"{who} is assigned as cover but is also on leave "
                        + $"{Range(clash.StartDate, clash.EndDate)}.",
                    Who = [Clash(clash)],
                });
            }
        }

        Person? subjectPerson = known.FirstOrDefault(person => person.Id == subject.EmployeeId);

        // No department, no colleagues and no headcount. A company that has not split
        // itself into departments yet is not short-staffed, it is unmeasured — and
        // warning "the whole company is already off" would be noise on every request.
        if (subjectPerson?.DepartmentId is not Guid departmentId)
        {
            return warnings;
        }

        // Their own other requests are left out as well as the one being decided. The
        // browser only excluded the row itself, which made no difference there because
        // overlapping your own leave is refused anyway — but "1 other member of the team
        // is already off: yourself" is the kind of sentence that has to be impossible.
        List<Away> alongside =
        [
            .. away.Where(other => other.DepartmentId == departmentId
                && other.EmployeeId != subject.EmployeeId
                && other.RequestId != subject.RequestId
                && Overlaps(other, subject)),
        ];

        string team = subjectPerson.DepartmentName ?? "this";

        if (alongside.Count > 0)
        {
            List<Away> readable =
                [.. alongside.Where(other => named is null || named.Contains(other.EmployeeId))];

            // Three names and a count, as the screen has been writing it. The rest are
            // in Who, so a client that wants all of them never has to parse the sentence.
            IReadOnlyList<string> names = [.. readable.Take(3).Select(other => other.Name)];
            int more = alongside.Count - names.Count;

            string plural = alongside.Count == 1 ? "" : "s";
            string verb = alongside.Count == 1 ? "is" : "are";

            warnings.Add(new LeaveWarningDto
            {
                Kind = LeaveWarningKind.ColleaguesAway,
                Message = $"{alongside.Count} other member{plural} of the {team} team "
                    + $"{verb} already off during these dates"
                    + (names.Count == 0
                        ? "."
                        : $" — {string.Join(", ", names)}"
                            + (more > 0 ? $" and {more} more" : string.Empty)
                            + "."),
                Who = [.. readable.Select(Clash)],
            });
        }

        int teamSize = headcount.GetValueOrDefault(departmentId);

        if (LeaveCoverage.WouldBeShortStaffed(teamSize, alongside.Count, ratio))
        {
            int atWork = LeaveCoverage.AtWorkIfApproved(teamSize, alongside.Count);
            int minimum = LeaveCoverage.MinimumAtWork(teamSize, ratio);

            warnings.Add(new LeaveWarningDto
            {
                Kind = LeaveWarningKind.ShortStaffed,
                Message = $"Approving this request would leave only {atWork} of {teamSize} "
                    + $"employees available in {team}, below the minimum of {minimum}.",
                TeamSize = teamSize,
                AtWorkIfApproved = atWork,
                MinimumAtWork = minimum,
            });
        }

        return warnings;
    }

    // The share of a department this company wants kept at work.
    //
    // The whole Settings object, not a property of it: it is jsonb behind a value
    // converter and opaque to the query translator, so selecting a field of it comes back
    // empty. And scoped by tenant id, because tenants are not themselves tenant-filtered —
    // an unfiltered read answers with some arbitrary company's figure. TenantDay
    // documents both at length.
    private async Task<decimal> RatioAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return LeaveCoverage.DefaultMinimumAtWorkRatio;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        decimal ratio = settings?.MinimumAtWorkRatio
            ?? LeaveCoverage.DefaultMinimumAtWorkRatio;

        // A nought here would read as "nobody has to be at work" and switch the warning
        // off silently, which is the one wrong value that looks like a configured one. An
        // absent property keeps its initializer, so this is not about old rows — it is
        // about a jsonb column that something other than the settings endpoint could
        // write.
        return LeaveCoverage.IsValidRatio(ratio)
            ? ratio
            : LeaveCoverage.DefaultMinimumAtWorkRatio;
    }

    private static bool Overlaps(Away other, LeaveSubject subject) =>
        other.StartDate <= subject.EndDate && other.EndDate >= subject.StartDate;

    private static LeaveClashDto Clash(Away other) =>
        new()
        {
            EmployeeId = other.EmployeeId,
            EmployeeName = other.Name,
            StartDate = other.StartDate,
            EndDate = other.EndDate,
            Status = other.Status,
        };

    private static string Range(DateOnly start, DateOnly end) =>
        start == end ? $"{start:d MMM}" : $"{start:d MMM} – {end:d MMM}";

    private sealed record Person(
        Guid Id,
        Guid? DepartmentId,
        string Name,
        string? DepartmentName);

    private sealed record Away(
        Guid RequestId,
        Guid EmployeeId,
        DateOnly StartDate,
        DateOnly EndDate,
        LeaveRequestStatus Status,
        Guid? DepartmentId,
        string Name);

    private sealed record Headcount(Guid DepartmentId, int Size);
}
