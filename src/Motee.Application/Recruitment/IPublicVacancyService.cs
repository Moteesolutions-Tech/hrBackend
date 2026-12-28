using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;

namespace Motee.Application.Recruitment;

public enum PublicVacancyOutcome
{
    Succeeded,

    // No such link, a link that has been reset, or a vacancy that has since been
    // deleted. One answer to all three, so probing tells nobody anything.
    LinkNotFound,

    // The vacancy is real and the link works, but it is not taking applications — closed,
    // filled, or past its expiry date. Distinct from LinkNotFound because the page can
    // still show the job and say so.
    NotAcceptingApplications,

    // A name or an email address missing, or an email that is not one.
    DetailsIncomplete,

    // The consent box unticked. The application is not stored at all: the lawful basis
    // for holding somebody's CV is the consent they gave, and a record with the box
    // cleared is a record we were never allowed to keep.
    ConsentRequired,

    // An answer refused by the form HR built — a required question left blank, a choice
    // that is not one of the options, a number outside its limits.
    AnswerRefused,

    // A file id that is not one of ours, or not one uploaded against this link.
    UnknownFile,

    // Already applied for this role with this email address. Refused rather than filed
    // twice: a hiring team reading two identical cards cannot tell a keen applicant from
    // a double-clicked button.
    AlreadyApplied,

    // The challenge did not pass. Only reachable where a Turnstile secret is configured;
    // with none, verification is off and this never happens.
    CaptchaFailed,
}

// What anybody holding the link may read about a vacancy.
//
// Deliberately not VacancyDto. That one carries the internal note, the budget, the
// hiring manager, the approval chain and the cost centre — all of it the company's own
// business, and all of it one careless projection away from the open internet. A separate
// type means a field added to the vacancy does not arrive here by accident, which is the
// entire point of there being two.
public sealed record PublicVacancyDto
{
    public required string CompanyName { get; init; }

    public string? CompanyLogoUrl { get; init; }

    public required string PositionTitle { get; init; }

    public string? Department { get; init; }

    public string? Location { get; init; }

    public required EmploymentType EmploymentType { get; init; }

    public string? JobDescription { get; init; }

    public string? Qualifications { get; init; }

    public IReadOnlyList<string>? RequiredSkills { get; init; }

    public DateOnly? ExpiryDate { get; init; }

    // Only sent when the advert says to publish the band. Left out rather than sent and
    // hidden: a client that renders a field it was given is not a bug anybody will find
    // before a candidate reads a colleague's salary.
    public decimal? SalaryMin { get; init; }

    public decimal? SalaryMax { get; init; }

    public JobAdvert? Advert { get; init; }

    public IReadOnlyList<ApplicationFormField>? ApplicationForm { get; init; }

    // Whether the form is open. False still returns the job, so somebody following an old
    // link reads what the role was rather than a dead end.
    public required bool IsAcceptingApplications { get; init; }
}

public sealed record PublicApplicationAnswerRequest
{
    public required string FieldId { get; init; }

    // One value, or several for a checkbox question. A file question sends the id the
    // upload endpoint gave back.
    public string? Value { get; init; }

    public IReadOnlyList<string>? Values { get; init; }
}

public sealed record PublicApplicationRequest
{
    public required string FirstName { get; init; }

    public required string LastName { get; init; }

    public required string Email { get; init; }

    public string? Phone { get; init; }

    public string? LinkedIn { get; init; }

    public Guid? CvFileId { get; init; }

    public Guid? CoverLetterFileId { get; init; }

    // Where they came from — the campaign parameter on the link. The applicant's own
    // browser sends it; it is a label for reporting, not a fact anybody has checked.
    public string? Source { get; init; }

    public IReadOnlyList<PublicApplicationAnswerRequest> Answers { get; init; } = [];

    // Has to be true. Named for what it is rather than modelled as required-and-true,
    // because "the box was not ticked" and "the field was missing" are the same refusal
    // and should read as one.
    public bool Consent { get; init; }

    // The Turnstile widget's token. Ignored entirely where no secret is configured, so
    // the page works before anybody has keys and starts being checked when they do.
    public string? CaptchaToken { get; init; }
}

public sealed record PublicVacancyResult
{
    public required PublicVacancyOutcome Outcome { get; init; }

    public PublicVacancyDto? Vacancy { get; init; }

    // The applicant-facing reason, where the refusal is specific enough to be worth one:
    // which question, which choice. Null otherwise, and the controller supplies the
    // general message.
    public string? Reason { get; init; }

    public bool Succeeded => Outcome == PublicVacancyOutcome.Succeeded;

    public static PublicVacancyResult Failed(
        PublicVacancyOutcome outcome, string? reason = null) =>
        new() { Outcome = outcome, Reason = reason };

    public static PublicVacancyResult Ok() =>
        new() { Outcome = PublicVacancyOutcome.Succeeded };
}

public sealed record PublicFileResult
{
    public required PublicVacancyOutcome Outcome { get; init; }

    public Guid? FileId { get; init; }

    public FileRejection? Rejection { get; init; }

    public bool Succeeded => Outcome == PublicVacancyOutcome.Succeeded && FileId is not null;

    public static PublicFileResult Failed(PublicVacancyOutcome outcome) =>
        new() { Outcome = outcome };

    public static PublicFileResult Refused(FileRejection rejection) =>
        new() { Outcome = PublicVacancyOutcome.Succeeded, Rejection = rejection };

    public static PublicFileResult Ok(Guid fileId) =>
        new() { Outcome = PublicVacancyOutcome.Succeeded, FileId = fileId };
}

public sealed record PublicFileUpload
{
    public required string FileName { get; init; }

    public string? ContentType { get; init; }

    public required Stream Content { get; init; }

    public required long SizeBytes { get; init; }
}

// The careers link: reading a job and applying for it, with no account.
//
// Every method takes the token and nothing else that identifies a company. The token is
// the only credential an applicant has, so it is the only thing that decides what is
// reachable — an endpoint taking a vacancy id would let anybody holding any link apply to
// any vacancy at any company.
public interface IPublicVacancyService
{
    Task<PublicVacancyDto?> ReadAsync(
        string token,
        CancellationToken cancellationToken = default);

    Task<PublicFileResult> UploadAsync(
        string token,
        PublicFileUpload upload,
        CancellationToken cancellationToken = default);

    Task<PublicVacancyResult> ApplyAsync(
        string token,
        PublicApplicationRequest request,
        CancellationToken cancellationToken = default);
}
