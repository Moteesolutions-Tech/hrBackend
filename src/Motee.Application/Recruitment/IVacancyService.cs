using Motee.Application.Common;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;

namespace Motee.Application.Recruitment;

// Vacancies.
//
// The status is partly derived. Draft, pending approval, on hold, closed and
// cancelled are decisions; open, interviewing, offer stage and filled are read
// off the pipeline every time the vacancy is described, so the badge cannot
// drift from the candidates it claims to summarise.
public interface IVacancyService
{
    Task<PagedResult<VacancyDto>> ListAsync(
        VacancyQuery query,
        CancellationToken cancellationToken = default);

    Task<VacancyDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<VacancyResult> CreateAsync(
        VacancyRequest request,
        CancellationToken cancellationToken = default);

    Task<VacancyResult> UpdateAsync(
        Guid id,
        VacancyRequest request,
        CancellationToken cancellationToken = default);

    // What ought to be sorted out before this goes live. Returned rather than
    // enforced so the screen can show the whole list at once; publishing then
    // refuses only on the blocking ones.
    Task<IReadOnlyList<PublishWarningDto>> WarningsAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // Sending the role for sign-off. A draft only: this is the step between
    // defining the role and advertising it.
    //
    // A company with no chain configured has it approved outright rather than
    // parked in a queue nobody owns — the same rule leave follows, and the
    // reason every vacancy published so far could go straight out.
    //
    // The signature is the submitter's own, where the chain asks for one: an
    // uploaded ApprovalSignature file, as POST /approvals takes. Ignored on a
    // vacancy converted from an approved workforce request, which skips the
    // chain entirely because the headcount was already signed off.
    Task<VacancyResult> SubmitAsync(
        Guid id,
        Guid? signatureFileId = null,
        CancellationToken cancellationToken = default);

    Task<VacancyResult> PublishAsync(Guid id, CancellationToken cancellationToken = default);

    Task<VacancyResult> HoldAsync(Guid id, CancellationToken cancellationToken = default);

    Task<VacancyResult> ResumeAsync(Guid id, CancellationToken cancellationToken = default);

    Task<VacancyResult> CloseAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<VacancyResult> CancelAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<VacancyOutcome> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    // Issues the careers link, or replaces it.
    //
    // One call for both, because they are the same act: there is no state in which a
    // company wants a second link beside the first. The first call mints one; a later call
    // mints another and the old one stops working everywhere it was shared, which is what
    // somebody asking for a reset is asking for.
    Task<VacancyResult> ResetPublicLinkAsync(
        Guid id,
        CancellationToken cancellationToken = default);
}

public sealed record VacancyDto
{
    public required Guid Id { get; init; }

    public string? Reference { get; init; }

    public required string PositionTitle { get; init; }

    public Guid? DepartmentId { get; init; }

    public string? Department { get; init; }

    public Guid? HiringManagerId { get; init; }

    public string? HiringManager { get; init; }

    // Who the hire reports to, which is not always who owns the hiring.
    public Guid? ReportingManagerId { get; init; }

    public string? ReportingManager { get; init; }

    public Guid? RecruiterId { get; init; }

    public string? Recruiter { get; init; }

    public Guid? HrBusinessPartnerId { get; init; }

    public string? HrBusinessPartner { get; init; }

    public required IReadOnlyList<Guid> InterviewPanel { get; init; }

    public required IReadOnlyList<string> InterviewPanelNames { get; init; }

    public required EmploymentType EmploymentType { get; init; }

    // Partly derived from the pipeline, which is why it comes back as the enum
    // rather than being read off the row by the caller.
    public required VacancyStatus Status { get; init; }

    public required HiringPriority HiringPriority { get; init; }

    public string? Location { get; init; }

    public required int Openings { get; init; }

    public decimal? SalaryMin { get; init; }

    public decimal? SalaryMax { get; init; }

    // The published band. Min and max are the numbers behind it.
    public string? SalaryBandName { get; init; }

    public string? Currency { get; init; }

    public string? JobDescription { get; init; }

    public required JobDescriptionSource JobDescriptionSource { get; init; }

    // A slug from the client's own catalogue, not a record here.
    public string? JobDescriptionTemplateId { get; init; }

    public Guid? JobDescriptionFileId { get; init; }

    // Months, for a post that ends. Null on a permanent one.
    public int? DurationMonths { get; init; }

    // ── where this vacancy came from, when it was authorised headcount ──────
    //
    // All null on a vacancy raised directly. Present together or not at all:
    // they are one fact — what was approved, and against which budget — and
    // the link lets a vacancy name the request behind it, which it could not
    // do before.
    public Guid? WorkforceRequestId { get; init; }

    public decimal? BudgetEstimate { get; init; }

    public string? Grade { get; init; }

    public string? CostCentreCode { get; init; }

    public Guid? BusinessUnitId { get; init; }

    public Domain.Workforce.HiringReason? HiringReason { get; init; }

    // The requester's case for the hire. Internal: it is the argument for
    // hiring somebody, not a description of the job, and it used to be
    // published to candidates as the latter.
    public string? InternalNote { get; init; }

    // The chain deciding whether the role may be advertised, when one is running.
    public Guid? ApprovalInstanceId { get; init; }

    public string? Qualifications { get; init; }

    public required IReadOnlyList<string> RequiredSkills { get; init; }

    public DateOnly? TargetStartDate { get; init; }

    public DateOnly? ExpiryDate { get; init; }

    // Past its closing date. Derived from the date, so it is right without a
    // job having run.
    public required bool HasExpired { get; init; }

    public required bool IsAcceptingApplications { get; init; }

    // Whether staff may apply through the internal jobs board. Read back as well as
    // set, because a recruiter who cannot see the flag cannot tell a role nobody
    // internal applied to from one they were never offered.
    public required bool OpenToInternalApplicants { get; init; }

    public required IReadOnlyList<CandidateStage> Stages { get; init; }

    // What the advert says in public, as distinct from what this record says. Null until
    // somebody writes one: a role can be approved and filled internally without ever
    // being advertised.
    public JobAdvert? Advert { get; init; }

    // The questions an applicant is asked, in the order HR put them.
    public required IReadOnlyList<ApplicationFormField> ApplicationForm { get; init; }

    public required IReadOnlyList<string> PostingPlatforms { get; init; }

    public required IReadOnlyList<VacancyFilterConstraint> FilterConstraints { get; init; }

    // The day this is set to go live, kept after publishing rather than cleared — so the
    // record says a role went out on the date somebody chose rather than looking as
    // though a human pressed the button.
    public DateOnly? ScheduledPublishAt { get; init; }

    // Why the last scheduled publish did not happen. Null when it has not failed, which
    // is almost always. Worth showing: a draft with a date on it and no explanation is
    // indistinguishable from one that was never scheduled.
    public string? ScheduledPublishFailure { get; init; }

    public required bool AutoCloseOnExpiry { get; init; }

    // The careers link's token, or null until it has been asked for. The client builds
    // the URL; the backend does not know which host the careers page is served from.
    public string? PublicToken { get; init; }

    public required PipelineCountsDto Pipeline { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? PublishedAt { get; init; }

    public DateTimeOffset? ClosedAt { get; init; }
}

// How the funnel stands. Counted rather than stored, so it cannot disagree
// with the candidates it describes.
public sealed record PipelineCountsDto
{
    public required int Openings { get; init; }

    public required int Hired { get; init; }

    public required int Remaining { get; init; }

    public required int Active { get; init; }

    public required int Rejected { get; init; }

    // Those who pulled out. Counted apart from Rejected, because a funnel that files
    // somebody who took another job as a rejection tells the hiring team their own
    // screening is worse than it is — and without a count of its own these candidates
    // appeared in neither total, so the numbers did not add up to the shortlist.
    public int Withdrawn { get; init; }

    // Who is in each column now. A board.
    public required IReadOnlyDictionary<CandidateStage, int> ByStage { get; init; }

    // Who ever got this far. A funnel.
    //
    // Not the same question as ByStage, and the difference is the whole of it: one
    // candidate at Offer leaves the Interview column at zero while the Interview step of
    // the funnel reads one. A client drawing a funnel from the columns reports a company
    // that interviews nobody, which is what was happening.
    //
    // Cumulative, so each step contains the ones after it and the first step is every
    // candidate. Only the stages this role runs.
    public required IReadOnlyDictionary<CandidateStage, int> Reached { get; init; }

    public required int OffersSent { get; init; }

    public required int OffersAccepted { get; init; }

    public required int OffersRejected { get; init; }

    // ── how long it took ────────────────────────────────────────────────────
    //
    // All three measured from the day the advert went out, or from the day the role was
    // raised where it never did — a role filled internally still took time to fill.

    // To the first offer somebody accepted. Null until one has been, which is not zero:
    // a role still out has no time-to-fill yet, and reporting zero would drag an average
    // down towards the roles nobody has filled.
    public int? DaysToFill { get; init; }

    // To the first offer going out — the half of the figure a recruiter can act on,
    // since the rest is the candidate deciding. Null until one has.
    public int? DaysToFirstOffer { get; init; }

    // To the day it closed, or to today while it is still running. Always answered, so a
    // role with no hire yet still reports its age.
    public required int DaysOpen { get; init; }
}

public sealed record PublishWarningDto
{
    public required string Field { get; init; }

    public required string Message { get; init; }

    // Blocking stops the publish; advisory does not. The distinction is whether
    // the vacancy would waste an applicant's time or merely attract the wrong
    // ones.
    public required bool IsBlocking { get; init; }
}

public sealed record VacancyRequest
{
    public required string PositionTitle { get; init; }

    public Guid? DepartmentId { get; init; }

    public Guid? HiringManagerId { get; init; }

    public Guid? ReportingManagerId { get; init; }

    public Guid? RecruiterId { get; init; }

    public Guid? HrBusinessPartnerId { get; init; }

    public IReadOnlyList<Guid>? InterviewPanel { get; init; }

    public required EmploymentType EmploymentType { get; init; }

    public HiringPriority HiringPriority { get; init; } = HiringPriority.Medium;

    public string? Location { get; init; }

    public int Openings { get; init; } = 1;

    public decimal? SalaryMin { get; init; }

    public decimal? SalaryMax { get; init; }

    public string? SalaryBandName { get; init; }

    public string? Currency { get; init; }

    public string? JobDescription { get; init; }

    // Where it came from. The source and the id it points at have to agree:
    // a template naming no template cannot answer "which one", which is the
    // only question the field exists to answer.
    public JobDescriptionSource JobDescriptionSource { get; init; }
        = JobDescriptionSource.Written;

    public string? JobDescriptionTemplateId { get; init; }

    public Guid? JobDescriptionFileId { get; init; }

    // Months, and only for an employment type that ends.
    public int? DurationMonths { get; init; }

    // ── carried from an approved workforce request ──────────────────────────
    //
    // Not on the form. These are set by the conversion, which is the only
    // caller that knows them, and they travel together because they are one
    // fact: what Finance signed off and against which budget.
    public Guid? WorkforceRequestId { get; init; }

    public decimal? BudgetEstimate { get; init; }

    public string? Grade { get; init; }

    public string? CostCentreCode { get; init; }

    public Guid? BusinessUnitId { get; init; }

    public Domain.Workforce.HiringReason? HiringReason { get; init; }

    // The requester's case, for HR to read while writing the advert — never
    // the advert itself.
    public string? InternalNote { get; init; }

    public string? Qualifications { get; init; }

    public IReadOnlyList<string>? RequiredSkills { get; init; }

    public DateOnly? TargetStartDate { get; init; }

    public DateOnly? ExpiryDate { get; init; }

    // Whether staff may apply through the internal jobs board. Nullable, so an update
    // that does not mention it leaves it alone rather than silently taking a role off
    // the board.
    public bool? OpenToInternalApplicants { get; init; }

    // Which of the five stages this role uses. Applicants and Hired are put
    // back if left out, so a role cannot be configured with no way in or out.
    public IReadOnlyList<CandidateStage>? Stages { get; init; }

    // The advert. Nullable, so an update that does not mention it leaves the one already
    // written alone — the chain builder and the advert editor are different screens, and
    // saving from one must not clear the other's work.
    public JobAdvert? Advert { get; init; }

    // The application form. Nullable for the same reason; an empty list clears it, which
    // is how HR removes every question they added.
    public IReadOnlyList<ApplicationFormField>? ApplicationForm { get; init; }

    // Which boards this role is advertised on. Nullable for the same reason as the form:
    // the advert editor and the chain builder are different screens, and a save from one
    // must not clear the other's work. An empty list clears it.
    public IReadOnlyList<string>? PostingPlatforms { get; init; }

    // Named filters over this role's own application form. Validated against the form in
    // the same request, so a question added and filtered on in one save works, and a
    // filter left pointing at a deleted question is refused rather than stored.
    public IReadOnlyList<VacancyFilterConstraint>? FilterConstraints { get; init; }

    // The day this should go live. Null in an update leaves whatever is set alone; use
    // ClearScheduledPublish to remove it, because "no date" and "do not touch the date"
    // are different instructions and one nullable field cannot say both.
    public DateOnly? ScheduledPublishAt { get; init; }

    public bool ClearScheduledPublish { get; init; }

    // Whether the closing date should close the vacancy rather than only stop
    // applications. Nullable so an update that does not mention it leaves it alone.
    public bool? AutoCloseOnExpiry { get; init; }
}

public sealed record VacancyQuery : PagedQuery
{
    public VacancyStatus? Status { get; init; }

    public Guid? DepartmentId { get; init; }

    public Guid? HiringManagerId { get; init; }

    // Only the ones still taking applications.
    public bool RecruitingOnly { get; init; }

    public string? Search { get; init; }
}

public enum VacancyOutcome
{
    Succeeded,
    NotFound,

    TitleRequired,

    // Nobody is answerable for the hire.
    HiringManagerRequired,

    // Applicants would have nothing to read.
    JobDescriptionRequired,

    OpeningsNotPositive,

    SalaryRangeInverted,

    // A length in months on a post that does not end. Refused rather than
    // stored and ignored, because a record contradicting itself leaves nothing
    // downstream able to decide which half to believe.
    DurationNotFixedTerm,

    DurationNotPositive,

    // The description's stated source and what it points at disagree: a
    // template with no template, an upload with no file, or something typed by
    // hand that carries one of them anyway.
    JobDescriptionSourceMismatch,

    ExpiryBeforeToday,

    // Publishing something already published, holding something not open, and
    // so on. The vacancy's paperwork has its own order.
    NotInThatState,

    // Advertising a role the company's own chain has not signed off. Distinct
    // from NotInThatState: the vacancy is in a state publishing accepts, and
    // what is missing is the sign-off rather than the paperwork order.
    NotApproved,

    // The chain exists and could not be started — most often because the step
    // resolves to nobody, such as a line-manager step where that manager has no
    // account to act with.
    //
    // Separate from NotApproved because it answers a different request: that one
    // refuses a publish and tells somebody to send it for approval, and telling
    // them that in reply to the send itself is worse than saying nothing.
    CouldNotStartApproval,

    // Deleting a vacancy people have applied to. Closing it keeps the funnel;
    // deleting it would take the applicants with it.
    HasCandidates,

    // Something wrong with the posting sites, the saved filters, or the two scheduling
    // dates. Which one is in VacancyResult.PostingRefusal, with the offending filter
    // named in Offending where naming one helps — "one of your filters is wrong" on a
    // screen holding eight of them is not an error message.
    PostingRefused,

    // The vacancy chain asks the person sending it for approval to sign a declaration
    // and none was sent. The draft is untouched: sign and send it again.
    //
    // Separate from CouldNotStartApproval because the two need opposite answers. That
    // one means go and ask an administrator to fix the chain; this one means the sender
    // can fix it themselves, now.
    SignatureRequired,
}

public sealed record VacancyResult
{
    public required VacancyOutcome Outcome { get; init; }

    public VacancyDto? Vacancy { get; init; }

    public VacancyPostingRefusal PostingRefusal { get; init; }

    public string? Offending { get; init; }

    // The approval engine's own sentence when it has one, which names the requirement
    // that was not met rather than the category.
    public string? Reason { get; init; }

    public bool Succeeded => Outcome == VacancyOutcome.Succeeded;

    public static VacancyResult Failed(VacancyOutcome outcome, string? reason = null) =>
        new() { Outcome = outcome, Reason = reason };

    public static VacancyResult Refused(
        VacancyPostingRefusal refusal, string? offending = null) =>
        new()
        {
            Outcome = VacancyOutcome.PostingRefused,
            PostingRefusal = refusal,
            Offending = offending,
        };

    public static VacancyResult Ok(VacancyDto vacancy) =>
        new() { Outcome = VacancyOutcome.Succeeded, Vacancy = vacancy };
}
