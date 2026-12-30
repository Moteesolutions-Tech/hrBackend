using Motee.Application.Common;
using Motee.Domain.Recruitment;

namespace Motee.Application.Recruitment;

// Applicants and their progress.
//
// Moving somebody is the only interesting operation here, and it is gated:
// nobody leaves the interview stage unrated, and nobody is hired without an
// accepted offer. Those rules live in the domain rather than in this service
// because the frontend's board enforces them too, and a rule held in one client
// is a rule every other client ignores.
public interface ICandidateService
{
    Task<PagedResult<CandidateDto>> ListAsync(
        CandidateQuery query,
        CancellationToken cancellationToken = default);

    Task<CandidateDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<CandidateResult> CreateAsync(
        CandidateRequest request,
        CancellationToken cancellationToken = default);

    Task<CandidateResult> UpdateAsync(
        Guid id,
        CandidateRequest request,
        CancellationToken cancellationToken = default);

    // Whether a move would be allowed, without making it. The board asks before
    // it lets a card be dropped, so the refusal reaches the user as a sentence
    // rather than as a snap-back.
    Task<MoveRefusal> CanMoveAsync(
        Guid id,
        CandidateStage to,
        CancellationToken cancellationToken = default);

    Task<CandidateResult> MoveAsync(
        Guid id,
        CandidateStage to,
        CancellationToken cancellationToken = default);

    Task<CandidateResult> RejectAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default);

    // Back into the running, at the stage they were rejected from.
    Task<CandidateResult> RestoreAsync(Guid id, CancellationToken cancellationToken = default);

    Task<CandidateResult> AssignOwnerAsync(
        Guid id,
        Guid? ownerEmployeeId,
        CancellationToken cancellationToken = default);

    // ── evidence ────────────────────────────────────────────────────────────

    Task<CandidateResult> ScoreAsync(
        Guid id,
        ScorecardRequest request,
        CancellationToken cancellationToken = default);

    Task<CandidateResult> SendOfferAsync(
        Guid id,
        OfferRequest request,
        CancellationToken cancellationToken = default);

    // What the candidate said. Accepted, rejected or withdrawn by the company.
    Task<CandidateResult> RespondToOfferAsync(
        Guid candidateId,
        Guid offerId,
        OfferResponseRequest request,
        CancellationToken cancellationToken = default);

    // ── the handoff ─────────────────────────────────────────────────────────

    // Turns a hire into somebody who works here: an employee record, an
    // invitation to complete the joiner wizard, and the onboarding behind it.
    //
    // This is the link the applicant → offer → hired → onboarding → employee
    // chain was missing. Until it existed, a hire was a card in a column and
    // somebody retyped their details into the employee form, which is how a
    // name gets spelled two ways and a start date gets lost.
    //
    // Idempotent on the employee it created, so inviting the same hire from the
    // stage table and from the drawer produces one person rather than two.
    //
    // workEmail is for companies that issue an address before day one. It is
    // recorded on the employee and never replaces the address the invitation
    // goes to, which is the one they applied with and the only one proved to
    // reach them.
    Task<CandidateResult> SendToOnboardingAsync(
        Guid id,
        string? workEmail = null,
        CancellationToken cancellationToken = default);
}

public sealed record CandidateDto
{
    public required Guid Id { get; init; }

    public required Guid VacancyId { get; init; }

    public string? VacancyTitle { get; init; }

    public required string Name { get; init; }

    public required string Email { get; init; }

    public string? Phone { get; init; }

    public string? Source { get; init; }

    // 1 to 5, or null for a candidate nobody has scored yet.
    public int? Rating { get; init; }

    public required CandidateStage Stage { get; init; }

    public required CandidateStatus Status { get; init; }

    public required IReadOnlyList<string> Skills { get; init; }

    public string? ExperienceSummary { get; init; }

    public string? Notes { get; init; }

    public string? LinkedIn { get; init; }

    public Guid? CvFileId { get; init; }

    public Guid? CoverLetterFileId { get; init; }

    // What they answered on the company's own questions, each with the question as it
    // stood when they answered it. Read-only here: an answer is what the applicant said,
    // and the hiring team editing it would make the shortlist a record of what HR wished
    // they had said.
    public IReadOnlyList<Domain.Recruitment.ApplicationAnswer> Answers { get; init; } = [];

    // How far they have got through each stage's gate: quiz sent, scored, passed. Read
    // with the candidate because the board renders it on the card, and a second request
    // per card would be one per applicant.
    //
    // Written only by the three gate endpoints. Nothing here is editable: a score the
    // client could set is a score anybody could set.
    public IReadOnlyDictionary<Domain.Recruitment.CandidateStage,
        Domain.Recruitment.CandidateGateProgress> GateProgress { get; init; } =
        new Dictionary<Domain.Recruitment.CandidateStage,
            Domain.Recruitment.CandidateGateProgress>();

    public Guid? OwnerEmployeeId { get; init; }

    public string? OwnerName { get; init; }

    public Guid? CreatedEmployeeId { get; init; }

    // ── what the accept did, beyond hiring them ─────────────────────────────
    //
    // Set only on the respond-to-offer response, and only where the company
    // has asked for onboarding to follow an acceptance. Null everywhere else,
    // which is why these are nullable: "false" means it was tried and did not
    // happen, and that is a different fact from "nobody asked for it".
    //
    // On the candidate rather than on the result envelope so the client reads
    // them where it already reads the new stage, in one response.
    public bool? OnboardingStarted { get; init; }

    // Why it did not start. The hire still stands — the screen says "Hired,
    // onboarding not started: the vacancy has no department" rather than
    // reporting a failure for a thing that succeeded.
    public string? OnboardingRefusal { get; init; }

    public string? RejectionReason { get; init; }

    public DateTimeOffset? RejectedAt { get; init; }

    public required DateTimeOffset AppliedAt { get; init; }

    // How many times this person has applied for this role, and when they last did.
    //
    // One card per person is deliberate — two rows for one applicant is a shortlist that
    // double-counts — but it meant a card that had been rejected and re-applied looked
    // identical to one nobody had ever decided on. These say why somebody is back.
    //
    // 1 and AppliedAt for an applicant who has applied once, which is almost all of them.
    public required int ApplicationCount { get; init; }

    public required DateTimeOffset LatestApplicationAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    // How long they have sat where they are. The number that says somebody has
    // gone quiet, which no amount of staring at a timestamp conveys.
    public required int DaysInStage { get; init; }

    public required IReadOnlyList<ScorecardDto> Scorecards { get; init; }

    // Across every rating. Null when nobody has met them, which is not zero.
    public decimal? Score { get; init; }

    public required IReadOnlyList<OfferDto> Offers { get; init; }
}

public sealed record ScorecardDto
{
    public required Guid Id { get; init; }

    public Guid? InterviewId { get; init; }

    public Guid? ByEmployeeId { get; init; }

    public string? ByName { get; init; }

    public required IReadOnlyList<ScorecardCriterion> Criteria { get; init; }

    // The average of the criteria, derived so it cannot disagree with them.
    public decimal? Overall { get; init; }

    public ScorecardRecommendation? Recommendation { get; init; }

    public string? Comment { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record OfferDto
{
    public required Guid Id { get; init; }

    public required OfferStatus Status { get; init; }

    public decimal? Salary { get; init; }

    public string? Currency { get; init; }

    public DateOnly? StartDate { get; init; }

    public string? Notes { get; init; }

    public Guid? AttachmentFileId { get; init; }

    public required DateTimeOffset SentAt { get; init; }

    public DateTimeOffset? RespondedAt { get; init; }

    public string? ResponseNote { get; init; }
}

public sealed record CandidateRequest
{
    public required Guid VacancyId { get; init; }

    public required string FirstName { get; init; }

    public required string LastName { get; init; }

    public required string Email { get; init; }

    public string? Phone { get; init; }

    public string? Source { get; init; }

    // 1 to 5, or null for a candidate nobody has scored yet. Anything outside that is
    // refused rather than clamped: a 9 is a mistake, and silently storing 5 would make
    // the rating distribution wrong in a way nobody could see.
    public int? Rating { get; init; }

    public IReadOnlyList<string>? Skills { get; init; }

    public string? ExperienceSummary { get; init; }

    public string? Notes { get; init; }

    public string? LinkedIn { get; init; }

    public Guid? CvFileId { get; init; }

    public Guid? CoverLetterFileId { get; init; }

    // Left out, this falls to the vacancy's recruiter rather than to nobody.
    public Guid? OwnerEmployeeId { get; init; }
}

public sealed record CandidateQuery : PagedQuery
{
    public Guid? VacancyId { get; init; }

    public CandidateStage? Stage { get; init; }

    public CandidateStatus? Status { get; init; }

    public Guid? OwnerEmployeeId { get; init; }

    // Where they came from, matched exactly and case-insensitively: a source is a
    // chosen label ("LinkedIn", "Referral") rather than free prose.
    public string? Source { get; init; }

    public int? Rating { get; init; }

    public string? Search { get; init; }
}

public sealed record ScorecardRequest
{
    public Guid? InterviewId { get; init; }

    public required IReadOnlyList<ScorecardCriterion> Criteria { get; init; }

    public ScorecardRecommendation? Recommendation { get; init; }

    public string? Comment { get; init; }
}

public sealed record OfferRequest
{
    public decimal? Salary { get; init; }

    public string? Currency { get; init; }

    public DateOnly? StartDate { get; init; }

    public string? Notes { get; init; }

    public Guid? AttachmentFileId { get; init; }
}

public sealed record OfferResponseRequest
{
    public required OfferStatus Status { get; init; }

    public string? ResponseNote { get; init; }
}

public enum CandidateOutcome
{
    Succeeded,
    NotFound,
    VacancyNotFound,

    NameRequired,
    EmailRequired,
    EmailInvalid,

    // The same person applying to the same vacancy twice. Their first
    // application is the one with the history on it.
    AlreadyApplied,

    // The vacancy is not taking applications — unpublished, closed, or past its
    // expiry date.
    NotAcceptingApplications,

    ReasonRequired,

    // A rating outside 1 to 5. Refused rather than clamped: a 9 is somebody's mistake,
    // and quietly storing 5 would skew the distribution with nothing to show why.
    RatingOutOfRange,

    // Restoring somebody who was never rejected.
    NotRejected,

    // A scorecard with no lines on it rates nothing.
    CriteriaRequired,

    ScoreOutOfRange,

    // Sending a second offer while one is still unanswered. Withdraw the first,
    // or record the answer.
    OfferOutstanding,

    OfferNotFound,

    // Answering an offer that already has an answer.
    OfferAlreadyAnswered,

    // Sent is the state an offer starts in, not an answer to it.
    NotAnAnswer,

    // Handing somebody to onboarding before they are hired. The pipeline's own
    // gates already guard the way into Hired, so this only ever fires when the
    // call skips the board entirely.
    NotHired,

    // Already handed over. Returned rather than silently doing it again,
    // because the second employee record would be a real person duplicated.
    AlreadyOnboarding,

    // The vacancy has no department, and an employee record needs one. Worth
    // its own outcome: the fix is on the vacancy, not on the candidate.
    DepartmentRequired,

    // The employee could not be created — usually because somebody already
    // works here under that address.
    CouldNotCreateEmployee,

    // The move itself was refused; the reason says which gate.
    MoveRefused,
}

public sealed record CandidateResult
{
    public required CandidateOutcome Outcome { get; init; }

    public CandidateDto? Candidate { get; init; }

    // Set only when the outcome is MoveRefused.
    public MoveRefusal Refusal { get; init; }

    public bool Succeeded => Outcome == CandidateOutcome.Succeeded;

    public static CandidateResult Failed(CandidateOutcome outcome) =>
        new() { Outcome = outcome };

    public static CandidateResult Refused(MoveRefusal refusal) =>
        new() { Outcome = CandidateOutcome.MoveRefused, Refusal = refusal };

    public static CandidateResult Ok(CandidateDto candidate) =>
        new() { Outcome = CandidateOutcome.Succeeded, Candidate = candidate };
}
