using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Files;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Domain.Files;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// The careers link: reading a job and applying for it, with no account.
//
// Everything here runs for a caller with no session, no tenant claim and no permissions.
// Three rules follow from that and are worth stating once rather than re-deriving at each
// method:
//
//   The token resolves the tenant. Nothing else does, and nothing takes an id the caller
//   supplies as evidence of which company it belongs to.
//
//   The query filter is off for the lookup and on for everything after. Finding the
//   vacancy has to cross tenants, because there is no current tenant yet to filter by;
//   once found, AmbientTenant is set and every later read is scoped like any other.
//
//   The public DTO is built by hand from named fields. A vacancy carries the internal
//   note, the budget and the cost centre, and the one projection on this path is the one
//   place a careless `with` would publish them.
internal sealed class PublicVacancyService(
    MoteeDbContext dbContext,
    IFileUploadService files,
    Application.Common.ICaptchaVerifier captcha,
    Application.Common.IRequestContext requestContext,
    ITenantLogoLinker logos,
    TimeProvider timeProvider) : IPublicVacancyService
{
    // 32 bytes, URL-safe. Long enough that a draft vacancy cannot be found by walking
    // tokens, short enough to sit in a link somebody pastes into a message.
    private const int TokenBytes = 32;

    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenBytes))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    public async Task<PublicVacancyDto?> ReadAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        if (await FindAsync(token, cancellationToken) is not Vacancy vacancy)
        {
            return null;
        }

        using IDisposable tenant = AmbientTenant.Use(vacancy.TenantId);

        string? department = vacancy.DepartmentId is Guid departmentId
            ? await dbContext.Departments
                .AsNoTracking()
                .Where(candidate => candidate.Id == departmentId)
                .Select(candidate => candidate.Name)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        var company = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(candidate => candidate.Id == vacancy.TenantId)
            .Select(candidate => new { candidate.Name, candidate.LogoFileId })
            .FirstOrDefaultAsync(cancellationToken);

        // The company's own day, so a vacancy expiring today is still open in Lagos when
        // it is already tomorrow somewhere else.
        DateOnly today = await TodayAsync(vacancy.TenantId, cancellationToken);
        bool publishSalary = vacancy.Advert?.PublishSalary ?? false;

        return new PublicVacancyDto
        {
            CompanyName = company?.Name ?? "This company",
            // Minted here rather than read as a column, and this is the one reader with
            // no caller at all. The signature is what makes the logo load for somebody
            // who is not signed in; a stored URL would have expired long before.
            CompanyLogoUrl = await logos.UrlForAsync(company?.LogoFileId, cancellationToken),
            PositionTitle = vacancy.PositionTitle,
            Department = department,
            Location = vacancy.Location,
            EmploymentType = vacancy.EmploymentType,
            JobDescription = vacancy.JobDescription,
            Qualifications = vacancy.Qualifications,
            RequiredSkills = vacancy.RequiredSkills.Count > 0 ? [.. vacancy.RequiredSkills] : null,
            ExpiryDate = vacancy.ExpiryDate,

            // Left out entirely unless the advert publishes the band. Sending the figures
            // and trusting the page not to render them is how an internal band reaches a
            // candidate.
            SalaryMin = publishSalary ? vacancy.SalaryMin : null,
            SalaryMax = publishSalary ? vacancy.SalaryMax : null,
            Advert = vacancy.Advert,
            ApplicationForm = vacancy.ApplicationForm.Count > 0
                ? [.. vacancy.ApplicationForm]
                : null,
            IsAcceptingApplications = Vacancies.IsAcceptingApplications(vacancy, today),
        };
    }

    public async Task<PublicFileResult> UploadAsync(
        string token,
        PublicFileUpload upload,
        CancellationToken cancellationToken = default)
    {
        if (await FindAsync(token, cancellationToken) is not Vacancy vacancy)
        {
            return PublicFileResult.Failed(PublicVacancyOutcome.LinkNotFound);
        }

        using IDisposable tenant = AmbientTenant.Use(vacancy.TenantId);

        DateOnly today = await TodayAsync(vacancy.TenantId, cancellationToken);

        // Asked before the file is stored rather than after. A closed vacancy should leave
        // nothing behind in the bucket for an application that was never going to be
        // accepted.
        if (!Vacancies.IsAcceptingApplications(vacancy, today))
        {
            return PublicFileResult.Failed(PublicVacancyOutcome.NotAcceptingApplications);
        }

        FileUploadResult stored = await files.UploadAsync(
            new FileUpload
            {
                // FilePolicy decides size and type. CandidateDocument is the narrowest
                // rule there is, because this is the only upload an anonymous caller can
                // reach.
                Purpose = FilePurpose.CandidateDocument,

                // Owned by the vacancy, which is what makes a file id checkable later: an
                // application may only name files uploaded against the same link.
                OwnerId = vacancy.Id,
                FileName = upload.FileName,
                ContentType = upload.ContentType ?? "application/octet-stream",
                Content = upload.Content,
                SizeBytes = upload.SizeBytes,
            },
            cancellationToken);

        return stored.Succeeded
            ? PublicFileResult.Ok(stored.File!.Id)
            : PublicFileResult.Refused(stored.Rejection);
    }

    public async Task<PublicVacancyResult> ApplyAsync(
        string token,
        PublicApplicationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await FindAsync(token, cancellationToken) is not Vacancy vacancy)
        {
            return PublicVacancyResult.Failed(PublicVacancyOutcome.LinkNotFound);
        }

        using IDisposable tenant = AmbientTenant.Use(vacancy.TenantId);

        DateOnly today = await TodayAsync(vacancy.TenantId, cancellationToken);

        if (!Vacancies.IsAcceptingApplications(vacancy, today))
        {
            return PublicVacancyResult.Failed(PublicVacancyOutcome.NotAcceptingApplications);
        }

        // Before anything is read or written, because this is the question that decides
        // whether to do any of the work at all. Passes straight through where no secret
        // is configured, which is every deployment until somebody sets one.
        if (!await captcha.VerifyAsync(
            request.CaptchaToken, requestContext.IpAddress, cancellationToken))
        {
            return PublicVacancyResult.Failed(PublicVacancyOutcome.CaptchaFailed);
        }

        // Nothing is stored without it. The lawful basis for holding somebody's CV is the
        // consent they gave, so an application with the box cleared is a record we were
        // never allowed to keep — checked before anything is written rather than after.
        if (!request.Consent)
        {
            return PublicVacancyResult.Failed(PublicVacancyOutcome.ConsentRequired);
        }

        string firstName = (request.FirstName ?? string.Empty).Trim();
        string lastName = (request.LastName ?? string.Empty).Trim();
        string email = (request.Email ?? string.Empty).Trim();

        if (firstName.Length == 0 || lastName.Length == 0 || !IsEmail(email))
        {
            return PublicVacancyResult.Failed(PublicVacancyOutcome.DetailsIncomplete);
        }

        // One application per address per vacancy. A hiring team reading two identical
        // cards cannot tell a keen applicant from a double-clicked button, and the refusal
        // is the honest answer: they have applied, and we have it.
        //
        // Compared here rather than in SQL, matching the hiring side's own check: the
        // addresses come back and are compared case-insensitively in memory, because a
        // database collation is not what decides whether two people are one.
        List<string> taken = await dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => candidate.VacancyId == vacancy.Id)
            .Select(candidate => candidate.Email)
            .ToListAsync(cancellationToken);

        if (taken.Any(theirs =>
            string.Equals(theirs, email, StringComparison.OrdinalIgnoreCase)))
        {
            return PublicVacancyResult.Failed(PublicVacancyOutcome.AlreadyApplied);
        }

        // Every file id the application names, checked against what this link uploaded.
        // An id from another vacancy, or one minted by a signed-in user elsewhere, is
        // refused rather than attached: a file reference is a read grant, and this one
        // would be handed out by anybody who could guess a guid.
        Guid[] claimed = [.. new[] { request.CvFileId, request.CoverLetterFileId }
            .Concat(request.Answers.SelectMany(FileIdsOf))
            .OfType<Guid>()
            .Distinct()];

        Dictionary<Guid, string> ours = claimed.Length == 0
            ? []
            : await dbContext.StoredFiles
                .AsNoTracking()
                .Where(file => claimed.Contains(file.Id)
                    && file.OwnerId == vacancy.Id
                    && file.Purpose == FilePurpose.CandidateDocument)
                .Select(file => new { file.Id, file.FileName })
                .ToDictionaryAsync(row => row.Id, row => row.FileName, cancellationToken);

        if (ours.Count != claimed.Length)
        {
            return PublicVacancyResult.Failed(PublicVacancyOutcome.UnknownFile);
        }

        if (ApplicationForms.Build(
            vacancy.ApplicationForm,
            [.. request.Answers.Select(answer => new SubmittedAnswer
            {
                FieldId = answer.FieldId,
                Values = Values(answer),
            })],
            ours,
            out string? refusal) is not List<ApplicationAnswer> answers)
        {
            return PublicVacancyResult.Failed(PublicVacancyOutcome.AnswerRefused, refusal);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        dbContext.Candidates.Add(new Candidate
        {
            Id = Guid.NewGuid(),
            TenantId = vacancy.TenantId,
            VacancyId = vacancy.Id,
            FirstName = firstName,
            LastName = lastName,
            Email = email,
            Phone = Trimmed(request.Phone),
            LinkedIn = Trimmed(request.LinkedIn),
            CvFileId = request.CvFileId,
            CoverLetterFileId = request.CoverLetterFileId,

            // What the link said, not what the backend worked out. A campaign parameter is
            // a label for reporting and nobody has verified it, which is why it is capped
            // rather than trusted.
            Source = Trimmed(request.Source) is string source && source.Length > 100
                ? source[..100]
                : Trimmed(request.Source),
            Answers = answers,
            Stage = CandidateStage.Applicants,
            Status = CandidateStatus.Active,
            AppliedAt = now,
            UpdatedAt = now,
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        return PublicVacancyResult.Ok();
    }

    // The vacancy a token names, across every tenant.
    //
    // IgnoreQueryFilters because there is no current tenant yet — resolving one is what
    // this call is for. Nothing else on this path reads unfiltered: the caller sets
    // AmbientTenant from what comes back and every later read is scoped normally.
    private async Task<Vacancy?> FindAsync(string token, CancellationToken cancellationToken)
    {
        string trimmed = (token ?? string.Empty).Trim();

        return trimmed.Length is 0 or > 64
            ? null
            : await dbContext.Vacancies
                .AsNoTracking()
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(
                    vacancy => vacancy.PublicToken == trimmed, cancellationToken);
    }

    // The company's own day. Read from settings rather than taken as UTC, because every
    // expiry comparison on this path is about which day it is where the company is.
    private async Task<DateOnly> TodayAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        string? zone = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), zone);
    }

    private static IEnumerable<Guid?> FileIdsOf(PublicApplicationAnswerRequest answer) =>
        Values(answer).Select(value => Guid.TryParse(value, out Guid id) ? id : (Guid?)null);

    private static IReadOnlyList<string> Values(PublicApplicationAnswerRequest answer) =>
        answer.Values is { Count: > 0 } many
            ? many
            : answer.Value is string one
                ? [one]
                : [];

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Deliberately not a full RFC check. The address is what a rejection letter is sent
    // to, so the only thing worth refusing is something that cannot be one at all —
    // anything stricter turns away real addresses, which on a careers form is a candidate
    // lost rather than an error corrected.
    private static bool IsEmail(string value)
    {
        int at = value.IndexOf('@', StringComparison.Ordinal);

        return at > 0
            && at < value.Length - 1
            && value.IndexOf('@', at + 1) < 0
            && value.LastIndexOf('.') > at + 1
            && !value.Any(char.IsWhiteSpace);
    }
}
