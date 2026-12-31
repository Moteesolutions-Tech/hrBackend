using Microsoft.EntityFrameworkCore;
using Motee.Application.Employees;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Employees;

internal sealed class WorkforceDataQualityService(
    MoteeDbContext dbContext,
    Authorization.EmployeeReach reach,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider) : IWorkforceDataQualityService
{
    // Who counts as a current employee. Leavers and soft-deleted records are left out:
    // counting somebody's unfinished profile after they go would make the company's
    // figure worse every time anybody left, which is the opposite of what it measures.
    //
    // Onboarded and Pending are in. A joiner whose record is half-filled is exactly the
    // profile this is for — excluding them would hide the gap while it is still cheap
    // to close.
    private static readonly EmployeeStatus[] Counted =
    [
        EmployeeStatus.Pending,
        EmployeeStatus.Onboarded,
        EmployeeStatus.Probation,
        EmployeeStatus.Active,
        EmployeeStatus.OnLeave,
        EmployeeStatus.Offboarding,
    ];

    public async Task<DataQualityDto> SummaryAsync(
        Viewer viewer,
        int lowest = 10,
        CancellationToken cancellationToken = default)
    {
        List<Employee> people = await ReachableAsync(viewer, null, cancellationToken);

        if (people.Count == 0)
        {
            return new DataQualityDto
            {
                // A hundred per cent of nothing. Not nought: a company with no employees
                // has no incomplete records, and showing 0% on its first day reads as a
                // failure rather than an empty state.
                Summary = new DataQualitySummaryDto
                {
                    Profiles = 0,
                    AverageCompletion = 100,
                    BelowTarget = 0,
                    MissingDocuments = 0,
                    Target = ProfileCompletion.Target,
                },
                Rows = [],
            };
        }

        Dictionary<Guid, ProfileCompletionResult> scores =
            await ScoreAsync(people, cancellationToken);

        Dictionary<Guid, string> departments = await DepartmentsOfAsync(people, cancellationToken);

        List<EmployeeCompletionRowDto> rows =
        [
            .. people
                .Select(person => new EmployeeCompletionRowDto
                {
                    EmployeeId = person.Id,
                    FullName = person.FullName,
                    JobTitle = person.JobTitle,
                    DepartmentName = person.DepartmentId is Guid department
                        ? departments.GetValueOrDefault(department)
                        : null,
                    Completion = Describe(scores[person.Id]),
                })
                .OrderBy(row => row.Completion.Score)
                .ThenBy(row => row.FullName, StringComparer.OrdinalIgnoreCase),
        ];

        return new DataQualityDto
        {
            Summary = new DataQualitySummaryDto
            {
                Profiles = people.Count,
                AverageCompletion = (int)Math.Round(
                    scores.Values.Sum(score => (decimal)score.Score) / scores.Count,
                    MidpointRounding.AwayFromZero),
                BelowTarget = scores.Values.Count(
                    score => score.Score < ProfileCompletion.Target),
                MissingDocuments = scores.Values.Count(score => score.MissingADocument),
                Target = ProfileCompletion.Target,
            },

            // Capped, because the tile shows three and a fuller list is a report. Still
            // ordered worst first, so the cap takes the ones worth chasing.
            Rows = [.. rows.Take(Math.Clamp(lowest, 1, 200))],
        };
    }

    public async Task<ProfileCompletionDto?> ForAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        List<Employee> people = await ReachableAsync(viewer, employeeId, cancellationToken);

        if (people.Count == 0)
        {
            return null;
        }

        Dictionary<Guid, ProfileCompletionResult> scores =
            await ScoreAsync(people, cancellationToken);

        return Describe(scores[employeeId]);
    }

    private async Task<List<Employee>> ReachableAsync(
        Viewer viewer,
        Guid? onlyThisOne,
        CancellationToken cancellationToken)
    {
        IQueryable<Employee> query = dbContext.Employees
            .AsNoTracking()
            .Where(employee => Counted.Contains(employee.Status));

        if (onlyThisOne is Guid id)
        {
            query = query.Where(employee => employee.Id == id);
        }

        // Narrowed to the reader's own scope. This names people and links to their
        // records, so it can be no broader than the register itself.
        if (!viewer.ReachesEveryone)
        {
            query = query.Where(employee => reach.IdsOf(viewer).Contains(employee.Id));
        }

        return await query.ToListAsync(cancellationToken);
    }

    private async Task<Dictionary<Guid, ProfileCompletionResult>> ScoreAsync(
        IReadOnlyList<Employee> people,
        CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. people.Select(person => person.Id)];

        CountryCode country = await CountryAsync(cancellationToken);
        DateOnly today = TenantClock.DayOf(timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

        // Eight set reads rather than eight per person. The dashboard asks this of every
        // current employee at once, so a per-employee query is the difference between
        // one page load and four hundred round trips.
        HashSet<Guid> withBank =
        [
            .. await dbContext.EmployeeBankDetails
                .AsNoTracking()
                .Where(details => ids.Contains(details.EmployeeId)
                    && details.AccountNumber != null
                    && details.AccountNumber != "")
                .Select(details => details.EmployeeId)
                .ToListAsync(cancellationToken),
        ];

        Dictionary<Guid, (bool National, bool Tax, bool Pension)> identifiers =
            await dbContext.EmployeeIdentityDocuments
                .AsNoTracking()
                .Where(record => ids.Contains(record.EmployeeId))
                .Select(record => new
                {
                    record.EmployeeId,
                    National = record.NationalIdNumber != null && record.NationalIdNumber != "",
                    Tax = record.TaxIdNumber != null && record.TaxIdNumber != "",
                    Pension = record.PensionId != null && record.PensionId != "",
                })
                .ToDictionaryAsync(
                    row => row.EmployeeId,
                    row => (row.National, row.Tax, row.Pension),
                    cancellationToken);

        Dictionary<Guid, int> guarantors = await dbContext.Guarantors
            .AsNoTracking()
            .Where(guarantor => guarantor.EmployeeId != null
                && ids.Contains(guarantor.EmployeeId.Value))
            .GroupBy(guarantor => guarantor.EmployeeId!.Value)
            .Select(group => new { EmployeeId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.EmployeeId, row => row.Count, cancellationToken);

        // An identity document is one filed against them in the Identity category, by
        // either route: HR filing it on their record, or the employee uploading it.
        List<(Guid EmployeeId, DocumentReviewStatus? Status)> identityDocuments =
        [
            .. (await dbContext.HrDocuments
                .AsNoTracking()
                .Where(document => document.Category == DocumentCategory.Identity
                    && document.TrashedAt == null
                    && document.UploadedByEmployeeId != null
                    && ids.Contains(document.UploadedByEmployeeId.Value))
                .Select(document => new
                {
                    EmployeeId = document.UploadedByEmployeeId!.Value,
                    document.ReviewStatus,
                })
                .ToListAsync(cancellationToken))
                .Select(row => (row.EmployeeId, row.ReviewStatus)),

            .. (await dbContext.DocumentShares
                .AsNoTracking()
                .Where(share => ids.Contains(share.EmployeeId))
                .Join(
                    dbContext.HrDocuments.Where(document =>
                        document.Category == DocumentCategory.Identity
                        && document.TrashedAt == null),
                    share => share.DocumentId,
                    document => document.Id,
                    (share, document) => new { share.EmployeeId, document.ReviewStatus })
                .ToListAsync(cancellationToken))
                .Select(row => (row.EmployeeId, row.ReviewStatus)),
        ];

        HashSet<Guid> withIdentity =
        [
            .. identityDocuments
                .Where(row => row.Status != DocumentReviewStatus.Rejected)
                .Select(row => row.EmployeeId),
        ];

        HashSet<Guid> identityRejected =
        [
            .. identityDocuments
                .Where(row => row.Status == DocumentReviewStatus.Rejected)
                .Select(row => row.EmployeeId),
        ];

        // Right to work, from the background checks rather than from a document
        // category. It is the check that matters in law, and the risk rules already read
        // it — scoring a different source here would let the dashboard and the risk
        // register disagree about the same person.
        List<(Guid EmployeeId, DateOnly? ExpiresOn)> rightToWork =
        [
            .. (await dbContext.EmployeeBackgroundChecks
                .AsNoTracking()
                .Where(check => ids.Contains(check.EmployeeId)
                    && check.Kind == BackgroundCheckKind.RightToWork
                    && check.Status == BackgroundCheckStatus.Cleared)
                .Select(check => new { check.EmployeeId, check.ExpiresOn })
                .ToListAsync(cancellationToken))
                .Select(row => (row.EmployeeId, row.ExpiresOn)),
        ];

        HashSet<Guid> rightToWorkInDate =
        [
            .. rightToWork
                .Where(row => row.ExpiresOn is null || row.ExpiresOn.Value >= today)
                .Select(row => row.EmployeeId),
        ];

        HashSet<Guid> rightToWorkLapsed =
        [
            .. rightToWork
                .Where(row => row.ExpiresOn is DateOnly on && on < today)
                .Select(row => row.EmployeeId),
        ];

        List<QualificationRow> qualifications = await dbContext.EmployeeQualifications
            .AsNoTracking()
            .Where(qualification => ids.Contains(qualification.EmployeeId))
            .Select(qualification => new QualificationRow
            {
                EmployeeId = qualification.EmployeeId,
                Kind = qualification.Kind,
                HasFile = qualification.DocumentFileId != null,
            })
            .ToListAsync(cancellationToken);

        Dictionary<Guid, int> languages = await dbContext.EmployeeLanguages
            .AsNoTracking()
            .Where(language => ids.Contains(language.EmployeeId))
            .GroupBy(language => language.EmployeeId)
            .Select(group => new { EmployeeId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.EmployeeId, row => row.Count, cancellationToken);

        Dictionary<Guid, int> skills = await dbContext.EmployeeSkills
            .AsNoTracking()
            .Where(skill => ids.Contains(skill.EmployeeId))
            .GroupBy(skill => skill.EmployeeId)
            .Select(group => new { EmployeeId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.EmployeeId, row => row.Count, cancellationToken);

        Dictionary<Guid, ProfileCompletionResult> scores = [];

        foreach (Employee person in people)
        {
            (bool national, bool tax, bool pension) =
                identifiers.GetValueOrDefault(person.Id, (false, false, false));

            List<QualificationRow> theirs =
            [
                .. qualifications.Where(row => row.EmployeeId == person.Id),
            ];

            scores[person.Id] = ProfileCompletion.Score(new ProfileCompletionInput
            {
                Country = country,
                HasDateOfBirth = person.DateOfBirth is not null,
                HasGender = Filled(person.Gender),
                HasNationality = Filled(person.Nationality),
                HasMaritalStatus = Filled(person.MaritalStatus),
                HasEmail = Filled(person.Email),
                HasPhone = Filled(person.Phone),
                HasAddress = Filled(person.Address),
                HasState = Filled(person.State),
                HasEmergencyContact = Filled(person.EmergencyContactName)
                    && Filled(person.EmergencyContactPhone),
                HasBankAccount = withBank.Contains(person.Id),
                HasNationalId = national,
                HasTaxId = tax,
                HasPensionId = pension,
                Guarantors = guarantors.GetValueOrDefault(person.Id),
                HasIdentityDocument = withIdentity.Contains(person.Id),

                // Only reported where there is nothing else on file: a rejected upload
                // followed by an accepted one is not a rejection anybody needs chasing.
                IdentityDocumentWasRejected = identityRejected.Contains(person.Id)
                    && !withIdentity.Contains(person.Id),
                HasRightToWorkCheck = rightToWorkInDate.Contains(person.Id),
                RightToWorkHasLapsed = rightToWorkLapsed.Contains(person.Id)
                    && !rightToWorkInDate.Contains(person.Id),
                Degrees = theirs.Count(row => row.Kind == QualificationKind.Degree),
                HasDegreeCertificate = theirs.Any(
                    row => row.Kind == QualificationKind.Degree && row.HasFile),
                EducationEntries = theirs.Count(row => Academic.Contains(row.Kind)),
                Memberships = theirs.Count(
                    row => row.Kind == QualificationKind.ProfessionalMembership),
                Languages = languages.GetValueOrDefault(person.Id),
                Skills = skills.GetValueOrDefault(person.Id),
            });
        }

        return scores;
    }

    // What counts as education history, as against a membership or a licence.
    private static readonly QualificationKind[] Academic =
    [
        QualificationKind.Degree,
        QualificationKind.Diploma,
        QualificationKind.Certificate,
        QualificationKind.Apprenticeship,
        QualificationKind.SchoolLeaving,
    ];

    private static ProfileCompletionDto Describe(ProfileCompletionResult result) => new()
    {
        Score = result.Score,
        Checks = result.Checks,
        Missing = result.Missing,
    };

    private async Task<Dictionary<Guid, string>> DepartmentsOfAsync(
        IReadOnlyList<Employee> people,
        CancellationToken cancellationToken)
    {
        List<Guid> ids =
        [
            .. people
                .Where(person => person.DepartmentId is not null)
                .Select(person => person.DepartmentId!.Value)
                .Distinct(),
        ];

        return ids.Count == 0
            ? []
            : await dbContext.Departments
                .AsNoTracking()
                .Where(department => ids.Contains(department.Id))
                .ToDictionaryAsync(
                    department => department.Id,
                    department => department.Name,
                    cancellationToken);
    }

    private async Task<CountryCode> CountryAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return CountryCode.Nigeria;
        }

        return await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.CountryCode)
            .FirstOrDefaultAsync(cancellationToken);
    }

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

    private static bool Filled(string? value) => !string.IsNullOrWhiteSpace(value);

    private sealed record QualificationRow
    {
        public required Guid EmployeeId { get; init; }

        public required QualificationKind Kind { get; init; }

        public required bool HasFile { get; init; }
    }
}
