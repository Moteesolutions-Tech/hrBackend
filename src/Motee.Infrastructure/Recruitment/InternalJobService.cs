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
                    ApplicationForm = row.ApplicationForm.Count > 0
                        ? [.. row.ApplicationForm]
                        : null,
                }),
        ];
    }

    public async Task<InternalApplicationResult> ApplyAsync(
        Guid vacancyId,
        Guid employeeId,
        InternalApplicationRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        InternalApplicationRequest asked = request ?? new InternalApplicationRequest();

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

        // Every file the application names, not only the CV.
        //
        // Both halves of this were wrong before. Only the CV was looked up, so a file
        // answering one of HR's own questions came back with no name and the shortlist
        // showed a guid. And nothing checked whose file it was: an id the caller simply
        // typed was attached, which is a read grant handed to anybody who could guess a
        // guid.
        //
        // The public link checks a file came from that link. A colleague has a session,
        // so the question here is whether they uploaded it themselves — which is also
        // what keeps one employee from attaching a colleague's medical note to their own
        // application.
        Guid[] claimed = [.. new[] { asked.CvFileId }
            .Concat(asked.Answers.SelectMany(FileIdsOf))
            .OfType<Guid>()
            .Distinct()];

        Dictionary<Guid, string> fileNames = [];

        if (claimed.Length > 0)
        {
            // Their account, read from the membership, as everything else that asks
            // "who is this person here" does.
            Guid? applicantUserId = await dbContext.TenantMemberships
                .AsNoTracking()
                .Where(membership => membership.EmployeeId == employeeId)
                .Select(membership => (Guid?)membership.UserId)
                .FirstOrDefaultAsync(cancellationToken);

            fileNames = applicantUserId is Guid uploader
                ? await dbContext.StoredFiles
                    .AsNoTracking()
                    .Where(file => claimed.Contains(file.Id)
                        && file.UploadedByUserId == uploader)
                    .Select(file => new { file.Id, file.FileName })
                    .ToDictionaryAsync(row => row.Id, row => row.FileName, cancellationToken)
                : [];

            if (fileNames.Count != claimed.Length)
            {
                return InternalApplicationResult.Refused(
                    InternalApplicationRefusal.UnknownFile);
            }
        }

        if (ApplicationForms.Build(
            vacancy.ApplicationForm,
            [.. asked.Answers.Select(answer => new SubmittedAnswer
            {
                FieldId = answer.FieldId,
                Values = answer.Values is { Count: > 0 } many
                    ? many
                    : answer.Value is string one ? [one] : [],
            })],
            fileNames,
            out string? refusal) is not List<ApplicationAnswer> answers)
        {
            return InternalApplicationResult.Refused(
                InternalApplicationRefusal.AnswerRefused, refusal);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        InternalApplication row = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            VacancyId = vacancyId,
            Status = InternalApplicationStatus.Submitted,
            Statement = Trimmed(asked.Statement),
            CandidateId = await CandidateForAsync(
                applicant, vacancyId, asked.CvFileId, answers, now, cancellationToken),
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

        // And the hiring side is told.
        //
        // Mirroring ran one way only: the board wrote onto the application and nothing
        // wrote back. So pulling out changed what the employee saw and nothing the hiring
        // team saw — the candidate stayed on the shortlist as Active, and interviews went
        // on being arranged for somebody who had already gone.
        await WithdrawCandidateAsync(application, cancellationToken);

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
    // Takes the candidate off the shortlist when their application is withdrawn.
    //
    // Only when nothing else of theirs is live. One shortlist row can carry more than one
    // application — re-applying after pulling out reuses the candidate on purpose — so
    // withdrawing the older of two would otherwise remove somebody who has a live
    // application on the same vacancy.
    //
    // A candidate already out of the running is left alone. Somebody the hiring team
    // rejected and who then withdrew is a rejection, and overwriting that would lose
    // whose decision ended it.
    private async Task WithdrawCandidateAsync(
        InternalApplication application,
        CancellationToken cancellationToken)
    {
        if (application.CandidateId is not Guid candidateId)
        {
            return;
        }

        bool stillRunning = await dbContext.InternalApplications
            .AnyAsync(
                row => row.CandidateId == candidateId
                    && row.Id != application.Id
                    && (row.Status == InternalApplicationStatus.Submitted
                        || row.Status == InternalApplicationStatus.UnderReview
                        || row.Status == InternalApplicationStatus.Shortlisted),
                cancellationToken);

        if (stillRunning)
        {
            return;
        }

        Candidate? candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(row => row.Id == candidateId, cancellationToken);

        if (candidate is null || Candidates.IsOutOfTheRunning(candidate.Status))
        {
            return;
        }

        candidate.Status = CandidateStatus.Withdrawn;
        candidate.UpdatedAt = timeProvider.GetUtcNow();
    }

    private async Task<Guid> CandidateForAsync(
        Employee applicant,
        Guid vacancyId,
        Guid? cvFileId,
        List<ApplicationAnswer> answers,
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
            // Back in the running, at the first stage.
            //
            // Reusing the row is deliberate — one person, one shortlist card — but it
            // meant a re-application landed on a card the hiring team had already closed.
            // Pulling out and applying again left the candidate Withdrawn, so the new
            // application was invisible on the board and the mirror could not write to it;
            // after a rejection it left them Rejected, which refuses every move.
            //
            // The earlier decision is not erased. It is on the application that carried
            // it, which keeps its own status, and the count and date below say how many
            // times this has happened.
            if (Candidates.IsOutOfTheRunning(existing.Status))
            {
                existing.Status = CandidateStatus.Active;
                existing.Stage = CandidateStage.Applicants;
                existing.UpdatedAt = now;
            }

            // This application's answers replace the last one's. The card is one person,
            // and what they say the second time is what they are being read on — the
            // earlier application keeps its own status, which is where the history of
            // having applied before lives.
            if (answers.Count > 0)
            {
                existing.Answers = answers;
                existing.UpdatedAt = now;
            }

            if (cvFileId is Guid replacement)
            {
                existing.CvFileId = replacement;
                existing.UpdatedAt = now;
            }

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
            CvFileId = cvFileId,
            Answers = answers,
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

        (int Count, DateTimeOffset? Latest) history =
            await HistoryAsync(application, cancellationToken);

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
            ApplicationCount = history.Count,
            LatestApplicationAt = history.Latest,
        };
    }

    // Counted on the pair, not on the candidate: a candidate can exist without an
    // internal application behind it at all, and "how many times have they applied to
    // this role" is a question about the person and the vacancy.
    private async Task<(int Count, DateTimeOffset? Latest)> HistoryAsync(
        InternalApplication application,
        CancellationToken cancellationToken)
    {
        List<DateTimeOffset> submissions = await dbContext.InternalApplications
            .AsNoTracking()
            .Where(row => row.EmployeeId == application.EmployeeId
                && row.VacancyId == application.VacancyId)
            .Select(row => row.SubmittedAt)
            .ToListAsync(cancellationToken);

        return submissions.Count == 0

            // The row being described is always one of them, so an empty list means the
            // caller holds an application that has not been saved yet.
            ? (1, application.SubmittedAt)
            : (submissions.Count, submissions.Max());
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // A file question answers with the file's id, so any answer value that parses as one
    // is a claim on a file and has to be checked like the CV.
    private static IEnumerable<Guid?> FileIdsOf(PublicApplicationAnswerRequest answer) =>
        (answer.Values is { Count: > 0 } many
            ? many
            : answer.Value is string one ? [one] : Array.Empty<string>())
        .Select(value => Guid.TryParse(value, out Guid id) ? id : (Guid?)null);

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
