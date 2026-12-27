using Microsoft.EntityFrameworkCore;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Internal mobility: the roles staff may apply for, and the applications they make.
//
// The salary band is deliberately absent from everything this returns. An internal jobs
// board is read by the colleagues of whoever currently holds the role, and the band is
// close enough to their pay to be a disclosure nobody authorised. HR reads it on the
// vacancy itself, where it is already gated.
internal sealed class InternalJobService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    EmployeeReach reach,
    TimeProvider timeProvider) : IInternalJobService
{
    public async Task<IReadOnlyList<InternalJobDto>> OpeningsAsync(
        Guid? employeeId = null,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await TodayAsync(cancellationToken);

        // Narrowed in the database on the same status set the rule uses, so the board
        // cannot be shorter than what the apply route accepts — a board missing a role
        // staff may apply for is as wrong as one offering a button that fails. The
        // closing date is settled below, where it can be compared to today's date.
        List<Vacancy> openings = await dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancy.OpenToInternalApplicants
                && InternalApplications.StatusesOpenToStaff.Contains(vacancy.Status))
            .ToListAsync(cancellationToken);

        // The whole rule, so the board and ApplyAsync answer identically.
        openings =
            [.. openings.Where(
                vacancy => InternalApplications.AcceptsInternalApplications(vacancy, today))];

        if (openings.Count == 0)
        {
            return [];
        }

        List<Guid> departmentIds =
            [.. openings.Where(row => row.DepartmentId != null)
                .Select(row => row.DepartmentId!.Value)
                .Distinct()];

        Dictionary<Guid, string> departments = await dbContext.Departments
            .AsNoTracking()
            .Where(department => departmentIds.Contains(department.Id))
            .ToDictionaryAsync(
                department => department.Id, department => department.Name, cancellationToken);

        // Their own live applications, so the board says "applied" rather than offering
        // a button that fails.
        Dictionary<Guid, InternalApplicationStatus> mine = [];

        if (employeeId is Guid who)
        {
            List<InternalApplication> theirs = await dbContext.InternalApplications
                .AsNoTracking()
                .Where(application => application.EmployeeId == who)
                .ToListAsync(cancellationToken);

            foreach (InternalApplication application in theirs
                .Where(row => InternalApplications.IsOpen(row.Status)))
            {
                mine[application.VacancyId] = application.Status;
            }
        }

        return
        [
            .. openings
                .OrderBy(row => row.PositionTitle)
                .Select(row => new InternalJobDto
                {
                    VacancyId = row.Id,
                    Reference = row.Reference,
                    Title = row.PositionTitle,
                    DepartmentId = row.DepartmentId,
                    DepartmentName = row.DepartmentId is Guid id
                        ? departments.GetValueOrDefault(id)
                        : null,
                    EmploymentType = row.EmploymentType,
                    Location = row.Location,
                    Openings = row.Openings,
                    JobDescription = row.JobDescription,
                    Qualifications = row.Qualifications,
                    RequiredSkills = [.. row.RequiredSkills],
                    TargetStartDate = row.TargetStartDate,
                    ExpiryDate = row.ExpiryDate,
                    AlreadyApplied = mine.ContainsKey(row.Id),
                    MyStatus = mine.TryGetValue(row.Id, out InternalApplicationStatus status)
                        ? status
                        : null,
                }),
        ];
    }

    public async Task<InternalApplicationResult> ApplyAsync(
        Guid vacancyId,
        Guid employeeId,
        string? statement,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == vacancyId, cancellationToken);

        if (vacancy is null)
        {
            return InternalApplicationResult.Failed(InternalJobOutcome.NotFound);
        }

        // The whole rule: a role can be flagged for internal applicants and since
        // closed, accepting an application to a filled vacancy wastes somebody's hope,
        // and a closing date that has passed already refuses external candidates.
        if (!InternalApplications.AcceptsInternalApplications(
            vacancy, await TodayAsync(cancellationToken)))
        {
            return InternalApplicationResult.Refused(InternalApplicationRefusal.NotOpen);
        }

        Employee? applicant = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(
                employee => employee.Id == employeeId
                    && employee.Status != EmployeeStatus.Deleted,
                cancellationToken);

        if (applicant is null)
        {
            return InternalApplicationResult.Failed(InternalJobOutcome.EmployeeNotFound);
        }

        // Applying twice is not two applications, and a second row would show the same
        // person twice on the shortlist.
        List<InternalApplication> existing = await dbContext.InternalApplications
            .AsNoTracking()
            .Where(application => application.EmployeeId == employeeId
                && application.VacancyId == vacancyId)
            .ToListAsync(cancellationToken);

        if (existing.Any(application => InternalApplications.IsOpen(application.Status)))
        {
            return InternalApplicationResult.Refused(
                InternalApplicationRefusal.AlreadyApplied);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        InternalApplication row = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            VacancyId = vacancyId,
            Status = InternalApplicationStatus.Submitted,
            Statement = Trimmed(statement),
            CandidateId = await CandidateForAsync(applicant, vacancyId, now, cancellationToken),
            SubmittedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.InternalApplications.Add(row);

        await dbContext.SaveChangesAsync(cancellationToken);

        return InternalApplicationResult.Ok(
            await DescribeAsync(row, cancellationToken));
    }

    public async Task<IReadOnlyList<InternalApplicationDto>?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        // Who has applied for what is a fact about them, and one their current manager
        // has no automatic business knowing — so this is narrowed like any other
        // personal record rather than open to whoever holds the recruitment module.
        if (!await reach.ReachesAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        if (!await dbContext.Employees
            .AnyAsync(employee => employee.Id == employeeId, cancellationToken))
        {
            return null;
        }

        List<InternalApplication> applications = await dbContext.InternalApplications
            .AsNoTracking()
            .Where(application => application.EmployeeId == employeeId)
            .OrderByDescending(application => application.SubmittedAt)
            .ToListAsync(cancellationToken);

        List<InternalApplicationDto> described = [];

        foreach (InternalApplication application in applications)
        {
            described.Add(await DescribeAsync(application, cancellationToken));
        }

        return described;
    }

    public async Task<InternalApplicationResult> WithdrawAsync(
        Guid applicationId,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        InternalApplication? application = await dbContext.InternalApplications
            .FirstOrDefaultAsync(row => row.Id == applicationId, cancellationToken);

        if (application is null)
        {
            return InternalApplicationResult.Failed(InternalJobOutcome.NotFound);
        }

        if (InternalApplications.CanWithdraw(application, employeeId)
            is InternalApplicationRefusal refusal
            && refusal != InternalApplicationRefusal.None)
        {
            return InternalApplicationResult.Refused(refusal);
        }

        // Withdrawn rather than deleted: that they applied and pulled out is a fact,
        // and deleting it would let the unique index accept a third application nobody
        // could explain.
        application.Status = InternalApplicationStatus.Withdrawn;
        application.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return InternalApplicationResult.Ok(
            await DescribeAsync(application, cancellationToken));
    }

    // Staff join the same shortlist as everybody else.
    //
    // A separate internal pipeline was the alternative, and it means two sets of stages,
    // two screens and a hiring manager comparing a shortlist against a list somewhere
    // else. Being an employee is a fact about the applicant, not a different kind of
    // hiring — so it is recorded as the source and the rest is the ordinary process.
    //
    // Reuses a candidate already on this vacancy with the same address: somebody who
    // applied through the public form before deciding to flag themselves internally is
    // one person, and two rows would put them on the shortlist twice.
    private async Task<Guid> CandidateForAsync(
        Employee applicant,
        Guid vacancyId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Candidate? existing = await dbContext.Candidates
            .FirstOrDefaultAsync(
                candidate => candidate.VacancyId == vacancyId
                    && candidate.Email == applicant.Email,
                cancellationToken);

        if (existing is not null)
        {
            return existing.Id;
        }

        Candidate candidate = new()
        {
            Id = Guid.NewGuid(),
            VacancyId = vacancyId,
            FirstName = applicant.FirstName,
            LastName = applicant.LastName,
            Email = applicant.Email,
            Phone = applicant.Phone,

            // Free text by design, and the one value the board reads to tell staff
            // apart from the market.
            Source = "internal",
            Stage = CandidateStage.Applicants,
            AppliedAt = now,
            UpdatedAt = now,
        };

        dbContext.Candidates.Add(candidate);

        return candidate.Id;
    }

    private async Task<InternalApplicationDto> DescribeAsync(
        InternalApplication application,
        CancellationToken cancellationToken)
    {
        var vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .Where(row => row.Id == application.VacancyId)
            .Select(row => new { row.PositionTitle, row.Reference, row.DepartmentId })
            .FirstOrDefaultAsync(cancellationToken);

        string? department = vacancy?.DepartmentId is Guid departmentId
            ? await dbContext.Departments
                .AsNoTracking()
                .Where(row => row.Id == departmentId)
                .Select(row => row.Name)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        return new InternalApplicationDto
        {
            Id = application.Id,
            EmployeeId = application.EmployeeId,
            VacancyId = application.VacancyId,
            Title = vacancy?.PositionTitle ?? string.Empty,
            Reference = vacancy?.Reference,
            DepartmentName = department,
            Status = application.Status,
            CandidateId = application.CandidateId,
            Statement = application.Statement,
            DecisionNote = application.DecisionNote,
            DecidedAt = application.DecidedAt,
            SubmittedAt = application.SubmittedAt,
            IsOpen = InternalApplications.IsOpen(application.Status),
        };
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken) =>
        TenantClock.DayOf(timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

    // Scoped by id, because tenants are not themselves tenant-scoped, and the whole
    // Settings object because it is jsonb behind a value converter.
    private async Task<string?> ZoneAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return settings?.TimeZoneId;
    }
}
