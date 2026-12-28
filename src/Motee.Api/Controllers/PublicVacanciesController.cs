using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Motee.Api.Contracts;
using Motee.Api.Http;
using Motee.Application.Recruitment;
using Motee.Domain.Files;

namespace Motee.Api.Controllers;

// The careers link. Anonymous by necessity: a candidate has no account and is never going
// to have one, which is what makes this different from every other door into the product.
//
// Three things hold it shut. The token is the only credential, so nothing here takes an id
// the caller supplies as evidence of which company it belongs to. The responses are built
// from a separate DTO that names its fields, so nothing internal can leak through a
// projection. And the two endpoints that cost something — storing a file, writing an
// applicant — are rate-limited harder than the read, which is meant to be shared widely.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/public/vacancies")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitSetup.CareersPolicy)]
public class PublicVacanciesController(IPublicVacancyService vacancies) : ApiControllerBase
{
    private const string LinkGone =
        "This link no longer works. The job may have been taken down, or the link "
        + "replaced. Check with whoever shared it.";

    private const string Closed = "This job is no longer taking applications.";

    [HttpGet("{token}")]
    [ProducesResponseType<PublicVacancyDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string token, CancellationToken cancellationToken) =>
        await vacancies.ReadAsync(token, cancellationToken) is PublicVacancyDto vacancy
            ? Ok(vacancy)
            : Failure<PublicVacancyDto>(MoteeStatusCodes.NotFound, LinkGone);

    // A CV, a cover letter, or a file answering one of HR's own questions.
    //
    // The applicant cannot use POST /files: that needs a session they will never have.
    // The file is stored against the vacancy, which is what lets the application below
    // check that every id it names came from this link.
    [HttpPost("{token}/files")]
    [ProducesResponseType<PublicFileDto>(StatusCodes.Status201Created)]
    [RequestSizeLimit(MaxCandidateFileBytes)]
    [EnableRateLimiting(RateLimitSetup.CareersWritePolicy)]
    public async Task<IActionResult> Upload(
        string token,
        [FromForm] IFormFile file,
        CancellationToken cancellationToken)
    {
        await using Stream content = file.OpenReadStream();

        PublicFileResult result = await vacancies.UploadAsync(
            token,
            new PublicFileUpload
            {
                FileName = file.FileName,
                ContentType = file.ContentType,
                Content = content,
                SizeBytes = file.Length,
            },
            cancellationToken);

        if (result.Succeeded)
        {
            return CreatedEnvelope(new PublicFileDto { Id = result.FileId!.Value }, "File added.");
        }

        return result.Rejection is FileRejection rejection
            ? Failure<PublicFileDto>(FileStatusFor(rejection), FileMessageFor(rejection))
            : Failure<PublicFileDto>(StatusFor(result.Outcome), MessageFor(result.Outcome, null));
    }

    [HttpPost("{token}/applications")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [EnableRateLimiting(RateLimitSetup.CareersWritePolicy)]
    public async Task<IActionResult> Apply(
        string token,
        PublicApplicationRequest request,
        CancellationToken cancellationToken)
    {
        PublicVacancyResult result = await vacancies.ApplyAsync(
            token, request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope<object?>(null, "Application sent. We will be in touch.")
            : Failure<object?>(
                StatusFor(result.Outcome), MessageFor(result.Outcome, result.Reason));
    }

    // Twenty megabytes, matching the CandidateDocument rule and what the form tells the
    // applicant. Declared here as well, because the framework limit has to refuse a
    // body before it is read into memory — the policy check happens after.
    private const long MaxCandidateFileBytes = 20 * 1024 * 1024;

    private static string StatusFor(PublicVacancyOutcome outcome) => outcome switch
    {
        PublicVacancyOutcome.LinkNotFound => MoteeStatusCodes.NotFound,

        // Not a bad request: the application is fine and the job is not open for it.
        PublicVacancyOutcome.NotAcceptingApplications
            or PublicVacancyOutcome.AlreadyApplied => MoteeStatusCodes.Conflict,

        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(PublicVacancyOutcome outcome, string? reason) =>
        outcome switch
        {
            PublicVacancyOutcome.LinkNotFound => LinkGone,
            PublicVacancyOutcome.NotAcceptingApplications => Closed,

            PublicVacancyOutcome.DetailsIncomplete =>
                "Please give your name and an email address we can reach you on.",

            PublicVacancyOutcome.ConsentRequired =>
                "Please agree to your details being held before sending the application.",

            // The question that was refused, where the service named it: "please answer
            // this" without saying which one leaves somebody re-reading a form of twenty
            // fields.
            PublicVacancyOutcome.AnswerRefused =>
                reason ?? "One of the answers could not be accepted.",

            PublicVacancyOutcome.UnknownFile =>
                "One of the attached files could not be found. Attach it again and resend.",

            PublicVacancyOutcome.AlreadyApplied =>
                "You have already applied for this job with this email address.",

            PublicVacancyOutcome.CaptchaFailed =>
                "Please complete the challenge again and resend.",

            _ => "The application could not be sent.",
        };

    private static string FileStatusFor(FileRejection rejection) => rejection switch
    {
        FileRejection.TooLarge => MoteeStatusCodes.PayloadTooLarge,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string FileMessageFor(FileRejection rejection) => rejection switch
    {
        FileRejection.Empty => "That file is empty.",
        FileRejection.TooLarge => "That file is larger than 20 MB.",
        FileRejection.DisallowedType or FileRejection.ContentDoesNotMatchType =>
            "Attach a PDF or a Word document.",
        _ => "That file could not be attached.",
    };
}

// The id of a stored file, which is all an applicant needs back: they send it with the
// application and never read the file again.
public sealed record PublicFileDto
{
    public required Guid Id { get; init; }
}
